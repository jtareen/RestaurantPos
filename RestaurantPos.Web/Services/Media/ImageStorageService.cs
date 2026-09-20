using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace RestaurantPos.Web.Services.Media;

/// <summary>How an upload is fitted to the stored size, and which folder it lands in.</summary>
public enum ImageProfile
{
    /// <summary>Menu item photo. Centre-cropped square, because the POS tiles are square.</summary>
    MenuItem,

    /// <summary>Deal photo. Same treatment as a menu item.</summary>
    Deal,

    /// <summary>Company logo. Fitted inside the box with its shape and transparency intact.</summary>
    Brand
}

public sealed record ImageSaveResult(bool Succeeded, string? Key, string? Error)
{
    public static ImageSaveResult Ok(string key) => new(true, key, null);
    public static ImageSaveResult Fail(string error) => new(false, null, error);
}

/// <summary>
/// Writes uploads to disk and turns stored keys into URLs. Singleton: it holds no per-request
/// state and the work is all filesystem.
///
/// Two rules hold the whole design together. Files are named after a hash of their own encoded
/// bytes, so a given file is immutable and can be cached forever, and identical uploads collapse
/// onto one file. And nothing here ever deletes: replacing an image writes a new file and
/// updates a path, leaving the old one for <see cref="MediaCleanupService"/>. The filesystem is
/// not transactional with Postgres, so a delete that succeeds beside a failed row update would
/// break a live item.
///
/// Image work is SkiaSharp, which the printing code already ships: MIT-licensed, so there is no
/// build-time license key and nothing to renew.
/// </summary>
public sealed class ImageStorageService(IOptions<ImageOptions> options, ILogger<ImageStorageService> logger)
{
    private readonly ImageOptions _options = options.Value;

    /// <summary>Keys look like "items/9f3a…c1.webp". Anything else never reaches the database.</summary>
    private static readonly Regex KeyPattern =
        new(@"^(items|deals|brand)/[a-f0-9]{32}\.webp$", RegexOptions.Compiled);

    public static bool IsValidKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && KeyPattern.IsMatch(key);

    /// <summary>Public URL for a stored key, or null when there is no image.</summary>
    public string? Url(string? key) =>
        IsValidKey(key) ? $"{_options.RequestPath}/{key}" : null;

    /// <summary>Called once at startup so an upload never fails on a missing folder.</summary>
    public void EnsureFolders()
    {
        foreach (var folder in new[] { "items", "deals", "brand" })
        {
            Directory.CreateDirectory(Path.Combine(_options.RootPath, folder));
        }
    }

    public async Task<ImageSaveResult> SaveAsync(
        Stream upload, ImageProfile profile, CancellationToken ct = default)
    {
        // Spooled to disk rather than a byte[]. Blazor Server holds that array for the life of
        // the circuit, and three tablets uploading at once is a real memory event on a small box.
        var scratch = Path.Combine(Path.GetTempPath(), $"pos-upload-{Guid.NewGuid():N}");

        try
        {
            await using (var file = File.Create(scratch))
            {
                await upload.CopyToAsync(file, ct);
            }

            // Decoding is CPU-bound and synchronous in Skia; keep it off the circuit's thread.
            var encoded = await Task.Run(() => Process(scratch, profile), ct);

            if (encoded.Error is not null)
            {
                return ImageSaveResult.Fail(encoded.Error);
            }

            var bytes = encoded.Bytes!;
            var hash = Convert.ToHexString(SHA256.HashData(bytes))[..32].ToLowerInvariant();
            var key = $"{Folder(profile)}/{hash}.webp";
            var destination = Path.Combine(_options.RootPath, Folder(profile), $"{hash}.webp");

            // Same bytes, same name: the file is already there and is byte-identical.
            if (!File.Exists(destination))
            {
                var staging = $"{destination}.{Guid.NewGuid():N}.tmp";

                await File.WriteAllBytesAsync(staging, bytes, ct);

                // Move is atomic on the same volume, so a reader never sees a half-written file.
                File.Move(staging, destination, overwrite: false);
            }

            return ImageSaveResult.Ok(key);
        }
        catch (IOException ex)
        {
            logger.LogError(ex, "Failed writing an upload to {Root}", _options.RootPath);
            return ImageSaveResult.Fail("Couldn't save that image. Try again.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected failure processing an upload");
            return ImageSaveResult.Fail("Couldn't process that image. Try again.");
        }
        finally
        {
            try
            {
                if (File.Exists(scratch)) File.Delete(scratch);
            }
            catch (IOException)
            {
                // A leftover temp file is Windows' problem, not the user's.
            }
        }
    }

    internal string RootPath => _options.RootPath;

    internal static string Folder(ImageProfile profile) => profile switch
    {
        ImageProfile.MenuItem => "items",
        ImageProfile.Deal => "deals",
        ImageProfile.Brand => "brand",
        _ => "items"
    };

    // ---- decoding and encoding ------------------------------------------------------------

    private readonly record struct Encoded(byte[]? Bytes, string? Error);

    private Encoded Process(string path, ImageProfile profile)
    {
        // Decoding is the validation. A thing Skia can decode is an image, whatever the extension
        // claimed; anything else gives no codec at all.
        using var codec = SKCodec.Create(path, out var openResult);

        if (codec is null)
        {
            logger.LogInformation("Upload rejected: not a readable image ({Result})", openResult);
            return new(null, "That file isn't an image we can read. Try a JPG or PNG.");
        }

        var info = codec.Info;

        // Checked from the header, before a single pixel is decoded. A 200KB file can expand to
        // gigabytes in memory if it is crafted to.
        if ((long)info.Width * info.Height > _options.MaxMegapixels * 1_000_000L)
        {
            return new(null, "That image is too large. Try one under 60 megapixels.");
        }

        var crop = profile != ImageProfile.Brand;
        var max = _options.MaxDimension;

        var decoded = Decode(codec, crop, max);

        if (decoded is null)
        {
            return new(null, "That file isn't an image we can read. Try a JPG or PNG.");
        }

        // Phone and camera files are stored sideways with a rotation flag. Applied first, so the
        // crop below is taken from the picture the way the user sees it. Orient takes ownership
        // of the decoded image, so only its result is disposed here.
        using var oriented = Orient(decoded, codec.EncodedOrigin);

        SKRect source;
        int width, height;

        if (crop)
        {
            // Centre-cropped square at exactly max x max, because the POS tiles are square.
            var side = Math.Min(oriented.Width, oriented.Height);
            source = SKRect.Create((oriented.Width - side) / 2f, (oriented.Height - side) / 2f, side, side);
            width = height = max;
        }
        else
        {
            // Fitted inside the box. Never upscaled: blowing a 90px logo up to 400 only makes it
            // blurry and bigger.
            source = SKRect.Create(0, 0, oriented.Width, oriented.Height);
            var scale = Math.Min(1f, Math.Min((float)max / oriented.Width, (float)max / oriented.Height));
            width = Math.Max(1, (int)Math.Round(oriented.Width * scale));
            height = Math.Max(1, (int)Math.Round(oriented.Height * scale));
        }

        using var final = Scale(oriented, source, width, height);
        using var pixmap = final.PeekPixels();

        // Skia's WebP encoder writes pixels only. The EXIF block (with a phone photo's GPS
        // position, i.e. the client's home address) never reaches the stored file.
        using var data = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, _options.Quality));

        return data is null
            ? new(null, "Couldn't process that image. Try again.")
            : new(data.ToArray(), null);
    }

    /// <summary>
    /// Decodes at a reduced size when the format allows it. JPEG can decode straight to 1/2, 1/4
    /// or 1/8 size, so a 12MP phone photo headed for a 400px tile is never held at full size.
    /// </summary>
    private static SKImage? Decode(SKCodec codec, bool crop, int max)
    {
        var full = codec.Info;

        // Orientation can swap width and height, but the side lengths are the same either way,
        // so the smaller and larger side are enough to size the decode.
        var shortSide = Math.Min(full.Width, full.Height);
        var longSide = Math.Max(full.Width, full.Height);
        var needed = crop ? (float)max / shortSide : (float)max / longSide;

        var size = full.Size;

        if (needed < 1f)
        {
            var scaled = codec.GetScaledDimensions(needed);

            // The codec may round to a size smaller than asked for; only take it if it still
            // covers the target, or the result would be upscaled from too little.
            var scaledShort = Math.Min(scaled.Width, scaled.Height);
            var scaledLong = Math.Max(scaled.Width, scaled.Height);

            if (crop ? scaledShort >= max : scaledLong >= max)
            {
                size = scaled;
            }
        }

        var target = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(target);

        var result = codec.GetPixels(target, bitmap.GetPixels());

        if (result != SKCodecResult.Success) return null;

        // A copy of the pixels, so the image owns its memory outright and outlives the bitmap
        // disposed here. (FromBitmap/ToRasterImage can hand back an object sharing the same
        // native handle, and disposing one then frees the other underneath it.)
        return SKImage.FromPixelCopy(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes);
    }

    /// <summary>
    /// Applies the EXIF orientation. Each matrix maps a source pixel (x, y) to where it belongs in
    /// the upright picture; the four that rotate by 90 degrees also swap width and height.
    ///
    /// Takes ownership of <paramref name="image"/>: it is either returned as it is (already
    /// upright) or disposed once the upright copy has been drawn. Exactly one object comes back,
    /// and the caller disposes that one only.
    /// </summary>
    private static SKImage Orient(SKImage image, SKEncodedOrigin origin)
    {
        float w = image.Width, h = image.Height;

        //                  scaleX skewX transX  skewY scaleY transY
        var (matrix, swap) = origin switch
        {
            SKEncodedOrigin.TopRight => (Matrix(-1, 0, w, 0, 1, 0), false), // mirrored
            SKEncodedOrigin.BottomRight => (Matrix(-1, 0, w, 0, -1, h), false), // 180
            SKEncodedOrigin.BottomLeft => (Matrix(1, 0, 0, 0, -1, h), false), // flipped
            SKEncodedOrigin.LeftTop => (Matrix(0, 1, 0, 1, 0, 0), true),  // transposed
            SKEncodedOrigin.RightTop => (Matrix(0, -1, h, 1, 0, 0), true),  // 90 clockwise
            SKEncodedOrigin.RightBottom => (Matrix(0, -1, h, -1, 0, w), true),  // transverse
            SKEncodedOrigin.LeftBottom => (Matrix(0, 1, 0, -1, 0, w), true),  // 90 anticlockwise
            _ => (SKMatrix.Identity, false)
        };

        if (matrix.IsIdentity) return image;

        try
        {
            var width = swap ? image.Height : image.Width;
            var height = swap ? image.Width : image.Height;

            using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            var canvas = surface.Canvas;

            canvas.Clear(SKColors.Transparent);
            canvas.SetMatrix(matrix);
            // Nearest: a flip or a quarter turn moves whole pixels onto whole pixels, so there is
            // nothing to interpolate and the upright copy is exact.
            canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));

            return surface.Snapshot();
        }
        finally
        {
            image.Dispose();
        }
    }

    private static SKMatrix Matrix(float scaleX, float skewX, float transX, float skewY, float scaleY, float transY) =>
        new(scaleX, skewX, transX, skewY, scaleY, transY, 0, 0, 1);

    /// <summary>
    /// Draws <paramref name="source"/> into a width x height image. Large reductions go in halving
    /// steps: bilinear sampling reads a 2x2 neighbourhood, so one big jump would skip most of the
    /// pixels and leave the result grainy. Each step stays within 2x, where bilinear is clean.
    /// </summary>
    private static SKImage Scale(SKImage image, SKRect source, int width, int height)
    {
        var current = image;
        var rect = source;
        var owned = false;

        while (rect.Width >= width * 2 && rect.Height >= height * 2)
        {
            var stepWidth = (int)Math.Ceiling(rect.Width / 2);
            var stepHeight = (int)Math.Ceiling(rect.Height / 2);

            var next = Draw(current, rect, stepWidth, stepHeight);

            if (owned) current.Dispose();

            current = next;
            owned = true;
            rect = SKRect.Create(0, 0, stepWidth, stepHeight);
        }

        var result = Draw(current, rect, width, height);

        if (owned) current.Dispose();

        return result;
    }

    private static SKImage Draw(SKImage image, SKRect source, int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;

        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(image, source, SKRect.Create(0, 0, width, height),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));

        return surface.Snapshot();
    }
}
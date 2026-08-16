using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

// MudBlazor is a global using for this project, and it has its own ResizeMode and Size. Aliased
// rather than fully qualified at each use, so the resize block still reads as one thought.
using ResizeMode = SixLabors.ImageSharp.Processing.ResizeMode;
using Size = SixLabors.ImageSharp.Size;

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

            var info = await Image.IdentifyAsync(scratch, ct);

            if ((long)info.Width * info.Height > _options.MaxMegapixels * 1_000_000L)
            {
                return ImageSaveResult.Fail("That image is too large. Try one under 60 megapixels.");
            }

            using var image = await Image.LoadAsync(scratch, ct);

            // AutoOrient first: phone and camera files carry a rotation flag that every other
            // operation would otherwise apply to the wrong axis.
            image.Mutate(x => x.AutoOrient());

            var mode = profile == ImageProfile.Brand ? ResizeMode.Max : ResizeMode.Crop;
            var max = _options.MaxDimension;

            // Never upscale. Blowing a 90px logo up to 400 only makes it blurry and bigger.
            if (image.Width > max || image.Height > max || mode == ResizeMode.Crop)
            {
                image.Mutate(x => x.Resize(new ResizeOptions
                {
                    Size = new Size(max, max),
                    Mode = mode,
                    Position = AnchorPositionMode.Center
                }));
            }

            // Phone photos carry GPS coordinates. The client's home address has no business
            // being embedded in their menu.
            image.Metadata.ExifProfile = null;
            image.Metadata.IptcProfile = null;
            image.Metadata.XmpProfile = null;

            using var encoded = new MemoryStream();

            await image.SaveAsync(encoded, new WebpEncoder { Quality = _options.Quality }, ct);

            var bytes = encoded.ToArray();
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
        catch (UnknownImageFormatException)
        {
            // Decoding is the validation. A thing that decodes is an image, whatever the
            // extension claimed.
            return ImageSaveResult.Fail("That file isn't an image we can read. Try a JPG or PNG.");
        }
        catch (IOException ex) when (File.Exists(Path.Combine(_options.RootPath)))
        {
            logger.LogError(ex, "Failed writing an upload to {Root}", _options.RootPath);
            return ImageSaveResult.Fail("Couldn't save that image. Try again.");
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
}
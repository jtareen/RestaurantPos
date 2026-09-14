using SixLabors.ImageSharp.ColorProfiles;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>A 1-bit image in the packing GS v 0 expects: MSB-first, row after row.</summary>
public readonly record struct RasterImage(int WidthBytes, int Height, byte[] Data);

public interface IPrintRasterizer
{
    /// <summary>
    /// One row: the Urdu name drawn left-to-right from <paramref name="indentDots"/>, with
    /// optional Latin text before it, after it, and right-aligned at the end of the line.
    ///
    /// Null when no usable Urdu font is loaded. The caller falls back to English rather than
    /// dropping the row.
    /// </summary>
    RasterImage? RenderUrduRow(
        string urduText,
        string? latinPrefix,
        string? latinSuffix,
        string? value,
        int widthDots,
        int indentDots,
        bool bold,
        float scaleFactor);

    /// <summary>Null when the bytes are not a readable image.</summary>
    RasterImage? RenderImage(byte[] imageBytes, int widthDots, PrintAlign align);

    /// <summary>
    /// False when the font file is missing or unreadable. The settings page can warn about it
    /// instead of the owner discovering it on a busy evening.
    /// </summary>
    bool IsUrduAvailable { get; }

    /// <summary>Exposed for the PNG preview renderer, which draws the same text to screen.</summary>
    SKTypeface? UrduTypeface { get; }

    SKTypeface MonospaceTypeface { get; }

    float UrduPixelSize { get; }
}

/// <summary>
/// Thermal printers carry no Nastaliq in ROM, so Urdu can only reach the paper as a picture.
/// SkiaSharp draws it and HarfBuzz shapes it — Urdu needs real shaping, not glyph-per-character
/// rendering, or the joins and ligatures come out as disconnected letterforms.
///
/// Both packages are MIT.
/// </summary>
public sealed class SkiaPrintRasterizer : IPrintRasterizer, IDisposable
{
    /// <summary>Thermal head resolution. Everything here is sized against it.</summary>
    private const float Dpi = 203f;

    /// <summary>Pixels darker than this become ink. Thermal paper has no greys.</summary>
    private const byte Threshold = 160;

    /// <summary>
    /// Latin text sharing a row with Urdu is drawn smaller than the Nastaliq beside it. Nastaliq
    /// needs the height for its joins; digits do not, and at parity they overwhelm the name.
    /// </summary>
    private const float LatinScale = 0.68f;

    private readonly PrintFontOptions _fonts;
    private readonly ILogger<SkiaPrintRasterizer> _logger;
    private readonly SKTypeface? _urdu;
    private readonly SKTypeface _monospace;
    private readonly SKShaper? _shaper;

    public SkiaPrintRasterizer(
        IPrinterConfigProvider config,
        IWebHostEnvironment environment,
        ILogger<SkiaPrintRasterizer> logger)
    {
        _fonts = config.Fonts;
        _logger = logger;

        var path = Path.Combine(environment.ContentRootPath, _fonts.UrduFontPath);

        // Loaded once at startup. Reading and shaping a font file per ticket during a rush would
        // be the slowest thing in the print path by an order of magnitude.
        if (File.Exists(path))
        {
            _urdu = SKTypeface.FromFile(path);

            if (_urdu is null)
            {
                // A .woff2 lands here: Skia reads TTF and OTF only. Worth saying out loud,
                // because the file is plainly sitting there and the failure otherwise looks
                // like the font was never configured.
                _logger.LogError(
                    "Urdu font at {Path} could not be parsed. Skia reads .ttf and .otf only — "
                    + "a .woff2 will always fail here. Urdu lines will print in English.", path);
            }
            else
            {
                _shaper = new SKShaper(_urdu);
            }
        }
        else
        {
            _logger.LogWarning(
                "Urdu font not found at {Path}. Urdu lines will print in English instead.", path);
        }

        _monospace =
            SKTypeface.FromFamilyName(_fonts.PreviewMonospaceFamily)
            ?? SKTypeface.FromFamilyName("monospace")
            ?? SKTypeface.Default;
    }

    public bool IsUrduAvailable => _urdu is not null && _shaper is not null;

    public SKTypeface? UrduTypeface => _urdu;

    public SKTypeface MonospaceTypeface => _monospace;

    public float UrduPixelSize => _fonts.UrduPointSize * Dpi / 72f;

    // ---- urdu ----

    public RasterImage? RenderUrduRow(
        string urduText,
        string? latinPrefix,
        string? latinSuffix,
        string? value,
        int widthDots,
        int indentDots,
        bool bold,
        float scaleFactor)
    {
        if (_urdu is null || _shaper is null || string.IsNullOrWhiteSpace(urduText)) return null;

        try
        {
            var size = UrduPixelSize * Math.Clamp(scaleFactor, 0.5f, 3f);

            using var urduFont = new SKFont(_urdu, size);

            // The Latin side stays Latin: Western digits are what prices are read in here, and a
            // monospace face keeps decimal points lining up down the column.
            using var latinFont = new SKFont(_monospace, size * LatinScale);

            var prefix = latinPrefix ?? "";
            var suffix = latinSuffix ?? "";
            var tail = value ?? "";

            var prefixWidth = prefix.Length == 0 ? 0f : latinFont.MeasureText(prefix);
            var suffixWidth = suffix.Length == 0 ? 0f : latinFont.MeasureText(suffix);
            var tailWidth = tail.Length == 0 ? 0f : latinFont.MeasureText(tail);

            var indent = Math.Clamp(indentDots, 0, Math.Max(widthDots - 1, 0));

            // What the name itself has to fit in on its first line, once everything sharing the
            // row has taken its share. Later lines get the full width back.
            var gap = size * 0.35f;
            var firstLineWidth = Math.Max(
                widthDots - indent - prefixWidth - suffixWidth - tailWidth - gap, size);

            var laterLineWidth = Math.Max(widthDots - indent, size);

            var lines = Wrap(urduText, urduFont, firstLineWidth, laterLineWidth);

            var metrics = urduFont.Metrics;
            var lineHeight = metrics.Descent - metrics.Ascent;

            // Nastaliq descends a long way below the baseline and some glyph combinations
            // overshoot the reported metrics, so each line gets a little headroom.
            var padding = size * 0.2f;
            var height = (int)Math.Ceiling(lines.Count * (lineHeight + padding) + padding);

            if (height <= 0) return null;

            using var bitmap = NewCanvas(widthDots, height, out var canvas);
            using var paint = NewInkPaint(bold);

            var baseline = -metrics.Ascent + padding;

            // Latin sits on the Urdu baseline rather than its own, which is what stops a
            // quantity floating above the name it belongs to.
            for (var i = 0; i < lines.Count; i++)
            {
                var x = (float)indent;

                if (i == 0 && prefix.Length > 0)
                {
                    canvas.DrawText(prefix, x, baseline, SKTextAlign.Left, latinFont, paint);
                    x += prefixWidth;
                }

                canvas.DrawShapedText(_shaper, lines[i], x, baseline, SKTextAlign.Left, urduFont, paint);

                if (i == 0 && suffix.Length > 0)
                {
                    canvas.DrawText(
                        suffix, x + MeasureShaped(lines[i], urduFont), baseline,
                        SKTextAlign.Left, latinFont, paint);
                }

                if (i == 0 && tail.Length > 0)
                {
                    canvas.DrawText(
                        tail, widthDots - tailWidth, baseline, SKTextAlign.Left, latinFont, paint);
                }

                baseline += lineHeight + padding;
            }

            canvas.Flush();
            return Pack(bitmap);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rasterise Urdu row");
            return null;
        }
    }

    // ---- images ----

    public RasterImage? RenderImage(byte[] imageBytes, int widthDots, PrintAlign align)
    {
        try
        {
            using var source = SKBitmap.Decode(imageBytes);
            if (source is null) return null;

            var target = source;
            SKBitmap? resized = null;

            // Scaled down only. Upscaling a small logo to full paper width just prints a
            // blurrier version of the same thing.
            if (source.Width > widthDots)
            {
                var height = Math.Max(
                    (int)Math.Round(source.Height * (widthDots / (double)source.Width)), 1);

                resized = source.Resize(new SKImageInfo(widthDots, height), SKSamplingOptions.Default);
                target = resized ?? source;
            }

            var offset = align switch
            {
                PrintAlign.Left => 0,
                PrintAlign.Center => (widthDots - target.Width) / 2,
                _ => widthDots - target.Width
            };

            using var bitmap = NewCanvas(widthDots, target.Height, out var canvas);
            canvas.DrawBitmap(target, new SKPoint(Math.Max(offset, 0), 0), SKSamplingOptions.Default);
            canvas.Flush();

            resized?.Dispose();
            return Pack(bitmap);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rasterise image for printing");
            return null;
        }
    }

    // ---- helpers ----

    private static SKBitmap NewCanvas(int width, int height, out SKCanvas canvas)
    {
        var bitmap = new SKBitmap(
            new SKImageInfo(Math.Max(width, 1), Math.Max(height, 1), SKColorType.Rgba8888, SKAlphaType.Opaque));

        canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        return bitmap;
    }

    private static SKPaint NewInkPaint(bool bold) => new()
    {
        Color = SKColors.Black,
        IsAntialias = true,

        // Faux-bold by stroking the fill. A separate bold face would be better, but one Urdu
        // font file is all a deployment can be relied on to have.
        Style = bold ? SKPaintStyle.StrokeAndFill : SKPaintStyle.Fill,
        StrokeWidth = bold ? 1.2f : 0f
    };

    private float MeasureShaped(string text, SKFont font)
    {
        if (_shaper is null || string.IsNullOrEmpty(text)) return 0f;

        var result = _shaper.Shape(text, font);

        return result.Points.Length == 0 ? 0f : result.Width;
    }

    /// <summary>
    /// Greedy word wrap measured on the shaped run, not on character counts — Urdu glyph widths
    /// have no relationship to string length.
    ///
    /// The first line is narrower than the rest, because it is the one sharing its row with a
    /// quantity or a price.
    /// </summary>
    private List<string> Wrap(string text, SKFont font, float firstWidth, float laterWidth)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        var current = "";

        foreach (var word in words)
        {
            var candidate = current.Length == 0 ? word : current + " " + word;
            var limit = lines.Count == 0 ? firstWidth : laterWidth;

            if (MeasureShaped(candidate, font) <= limit || current.Length == 0)
            {
                current = candidate;
                continue;
            }

            lines.Add(current);
            current = word;
        }

        if (current.Length > 0) lines.Add(current);
        if (lines.Count == 0) lines.Add(text);

        return lines;
    }

    /// <summary>Greyscale to one bit per dot, MSB-first, padded to whole bytes per row.</summary>
    private static RasterImage Pack(SKBitmap bitmap)
    {
        var widthBytes = (bitmap.Width + 7) / 8;
        var data = new byte[widthBytes * bitmap.Height];

        var pixels = bitmap.GetPixelSpan();
        var stride = bitmap.RowBytes;
        var bytesPerPixel = bitmap.BytesPerPixel;

        for (var y = 0; y < bitmap.Height; y++)
        {
            var rowStart = y * widthBytes;
            var sourceRow = y * stride;

            for (var x = 0; x < bitmap.Width; x++)
            {
                var index = sourceRow + x * bytesPerPixel;
                if (index >= pixels.Length) break;

                // Rgba8888, and the canvas only ever holds greys, so the red channel is the
                // luminance.
                if (pixels[index] >= Threshold) continue;

                data[rowStart + (x >> 3)] |= (byte)(0x80 >> (x & 7));
            }
        }

        return new RasterImage(widthBytes, bitmap.Height, data);
    }

    public void Dispose()
    {
        _shaper?.Dispose();
        _urdu?.Dispose();
        _monospace.Dispose();
    }
}
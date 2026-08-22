using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>A 1-bit image in the packing GS v 0 expects: MSB-first, row after row.</summary>
public readonly record struct RasterImage(int WidthBytes, int Height, byte[] Data);

public interface IPrintRasterizer
{
    /// <summary>Null when no usable Urdu font is loaded — the caller skips the line.</summary>
    RasterImage? RenderUrdu(string text, int widthDots, PrintAlign align, bool bold, float scaleFactor);

    /// <summary>Urdu label on the right, value on the left, as one full-width bitmap.</summary>
    RasterImage? RenderUrduColumns(string labelUr, string value, int widthDots, bool bold, float scaleFactor);

    /// <summary>Null when the bytes are not a readable image.</summary>
    RasterImage? RenderImage(byte[] imageBytes, int widthDots, PrintAlign align);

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
                _logger.LogError("Urdu font at {Path} could not be parsed", path);
            }
            else
            {
                _shaper = new SKShaper(_urdu);
            }
        }
        else
        {
            _logger.LogWarning(
                "Urdu font not found at {Path}. Urdu lines will be omitted from tickets.", path);
        }

        _monospace =
            SKTypeface.FromFamilyName(_fonts.PreviewMonospaceFamily)
            ?? SKTypeface.FromFamilyName("monospace")
            ?? SKTypeface.Default;
    }

    public SKTypeface? UrduTypeface => _urdu;

    public SKTypeface MonospaceTypeface => _monospace;

    public float UrduPixelSize => _fonts.UrduPointSize * Dpi / 72f;

    // ---- urdu ----

    public RasterImage? RenderUrdu(string text, int widthDots, PrintAlign align, bool bold, float scaleFactor)
    {
        if (_urdu is null || _shaper is null || string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            var size = UrduPixelSize * Math.Clamp(scaleFactor, 0.5f, 3f);
            using var font = new SKFont(_urdu, size);

            var lines = Wrap(text, font, widthDots);

            var metrics = font.Metrics;
            var lineHeight = metrics.Descent - metrics.Ascent;

            // Nastaliq descends a long way below the baseline and some glyph combinations
            // overshoot the reported metrics, so each line gets a little headroom.
            var padding = size * 0.2f;
            var height = (int)Math.Ceiling(lines.Count * (lineHeight + padding) + padding);

            if (height <= 0) return null;

            using var bitmap = NewCanvas(widthDots, height, out var canvas);
            using var paint = NewInkPaint(bold);

            var y = -metrics.Ascent + padding;

            foreach (var line in lines)
            {
                var width = MeasureShaped(line, font);
                var x = align switch
                {
                    PrintAlign.Left => 0f,
                    PrintAlign.Center => (widthDots - width) / 2f,
                    _ => widthDots - width
                };

                canvas.DrawShapedText(_shaper, line, Math.Max(x, 0), y, font, paint);
                y += lineHeight + padding;
            }

            canvas.Flush();
            return Pack(bitmap);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rasterise Urdu text");
            return null;
        }
    }

    public RasterImage? RenderUrduColumns(
        string labelUr, string value, int widthDots, bool bold, float scaleFactor)
    {
        if (_urdu is null || _shaper is null) return null;

        try
        {
            var size = UrduPixelSize * Math.Clamp(scaleFactor, 0.5f, 3f);

            using var urduFont = new SKFont(_urdu, size);

            // The value stays Latin: Western digits are what everyone here reads prices in, and
            // a monospace face keeps the decimal points lining up down the column.
            using var valueFont = new SKFont(_monospace, size * 0.85f);

            var metrics = urduFont.Metrics;
            var lineHeight = metrics.Descent - metrics.Ascent;
            var padding = size * 0.2f;
            var height = (int)Math.Ceiling(lineHeight + padding * 2);

            using var bitmap = NewCanvas(widthDots, height, out var canvas);
            using var paint = NewInkPaint(bold);

            var baseline = -metrics.Ascent + padding;

            // Label right, value left: reading order for an Urdu bill runs the other way, so the
            // label sits where the eye starts.
            var labelWidth = MeasureShaped(labelUr, urduFont);
            canvas.DrawShapedText(
                _shaper, labelUr, Math.Max(widthDots - labelWidth, 0), baseline, urduFont, paint);

            canvas.DrawText(value, 0, baseline, SKTextAlign.Left, valueFont, paint);

            canvas.Flush();
            return Pack(bitmap);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rasterise Urdu column row");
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
            canvas.DrawBitmap(target, Math.Max(offset, 0), 0);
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
    /// </summary>
    private List<string> Wrap(string text, SKFont font, int widthDots)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        var current = "";

        foreach (var word in words)
        {
            var candidate = current.Length == 0 ? word : current + " " + word;

            if (MeasureShaped(candidate, font) <= widthDots || current.Length == 0)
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
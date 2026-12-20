using SkiaSharp;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// Draws a document to a PNG at true printer resolution.
///
/// Worth its weight for one reason: with no hardware on site, this is the only way to see that
/// the Urdu shaping actually produced joined Nastaliq rather than a row of isolated letterforms.
/// A plain-text dump cannot tell you that, because the text file shows the string, not the
/// bitmap the printer would receive.
/// </summary>
public sealed class PrintPreviewRenderer
{
    private readonly IPrintRasterizer _rasterizer;
    private readonly BillSheetPainter _painter;
    private readonly ILogger<PrintPreviewRenderer> _logger;

    public PrintPreviewRenderer(
        IPrintRasterizer rasterizer, BillSheetPainter painter, ILogger<PrintPreviewRenderer> logger)
    {
        _rasterizer = rasterizer;
        _painter = painter;
        _logger = logger;
    }

    public byte[]? Render(PrintDocument document, PrinterConfig config)
    {
        try
        {
            var width = config.PaperWidthDots;

            // Two passes: the first collects each block's bitmap so the canvas can be allocated
            // at exactly the right height. Guessing and cropping produces a preview that lies
            // about where the cut falls.
            var strips = new List<SKBitmap>();

            foreach (var block in document.Blocks)
            {
                var strip = RenderBlock(block, config);
                if (strip is not null) strips.Add(strip);
            }

            var height = strips.Sum(s => s.Height);
            if (height <= 0) return null;

            using var sheet = new SKBitmap(
                new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));

            using (var canvas = new SKCanvas(sheet))
            {
                canvas.Clear(SKColors.White);

                var y = 0;

                foreach (var strip in strips)
                {
                    canvas.DrawBitmap(strip, new SKPoint(0, y), SKSamplingOptions.Default);
                    y += strip.Height;
                }

                canvas.Flush();
            }

            foreach (var strip in strips) strip.Dispose();

            using var image = SKImage.FromBitmap(sheet);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);

            return data.ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to render preview for {Description}", document.Description);
            return null;
        }
    }

    private SKBitmap? RenderBlock(PrintBlock block, PrinterConfig config)
    {
        var width = config.PaperWidthDots;

        // Urdu blocks go through the real rasteriser and are unpacked back to pixels, so the
        // preview shows exactly what the printer would burn — thresholding, ink and all.
        return block switch
        {
            UrduRow row => RenderUrdu(row, config),

            Raster raster => FromRaster(_rasterizer.RenderImage(raster.ImageBytes, width, raster.Align)),

            TextLine line => DrawMonospace(line.Text, line.Align, line.Bold, line.Scale, config),

            Columns columns => DrawMonospace(
                Compose(columns, config), PrintAlign.Left, columns.Bold, columns.Scale, config),

            // Approximated at the largest size on the line. The preview is for checking layout
            // and shaping, and mixing sizes inside one strip would cost more than it tells you.
            MixedLine mixed => DrawMonospace(
                Compose(mixed, config),
                PrintAlign.Left,
                mixed.Segments.Any(s => s.Bold),
                TextScale.Normal,
                config),

            Divider divider => DrawMonospace(
                new string(divider.Character, config.CharactersPerLine),
                PrintAlign.Left, false, TextScale.Normal, config),

            Blank blank => Empty(width, LineHeight(config, TextScale.Normal) * Math.Max(blank.Lines, 1)),

            BillSheet sheet => RenderSheet(sheet, config),

            _ => null
        };
    }

    /// <summary>
    /// The exact 1-bit picture the printer is sent, or the text bill stacked up when it can't be
    /// drawn, which is what the printer would get instead.
    /// </summary>
    private SKBitmap? RenderSheet(BillSheet sheet, PrinterConfig config)
    {
        var raster = _painter.Paint(sheet.Model, sheet.Language, config.PaperWidthDots);
        if (raster is not null) return FromRaster(raster);

        var strips = sheet.Fallback
            .Select(block => RenderBlock(block, config))
            .OfType<SKBitmap>()
            .ToList();

        var height = strips.Sum(s => s.Height);

        if (height <= 0)
        {
            foreach (var strip in strips) strip.Dispose();
            return null;
        }

        var bitmap = new SKBitmap(
            new SKImageInfo(config.PaperWidthDots, height, SKColorType.Rgba8888, SKAlphaType.Opaque));

        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);

            var y = 0;

            foreach (var strip in strips)
            {
                canvas.DrawBitmap(strip, new SKPoint(0, y), SKSamplingOptions.Default);
                y += strip.Height;
                strip.Dispose();
            }

            canvas.Flush();
        }

        return bitmap;
    }

    /// <summary>
    /// Falls back the same way the printer does, so a preview taken with no Urdu font installed
    /// shows the English ticket that would actually come out rather than a gap.
    /// </summary>
    private SKBitmap? RenderUrdu(UrduRow row, PrinterConfig config)
    {
        var cell = config.PaperWidthDots / Math.Max(config.CharactersPerLine, 1);
        var indentDots = Math.Clamp(row.Indent, 0, 8) * cell;

        var raster = _rasterizer.RenderUrduRow(
            row.UrduText, row.LatinPrefix, row.LatinSuffix, row.Value,
            config.PaperWidthDots, indentDots, row.Bold, row.ScaleFactor);

        if (raster is not null) return FromRaster(raster);

        return DrawMonospace(
            Compose(
                new Columns(
                    (row.LatinPrefix ?? "") + row.FallbackText + (row.LatinSuffix ?? ""),
                    row.Value ?? "",
                    row.Bold,
                    row.FallbackScale,
                    row.Indent),
                config),
            PrintAlign.Left,
            row.Bold,
            row.FallbackScale,
            config);
    }

    private static string Compose(Columns columns, PrinterConfig config)
    {
        var width = config.CharactersPerLine;
        var right = columns.Right ?? "";
        var indent = new string(' ', Math.Clamp(columns.Indent, 0, 8));
        var padding = Math.Max(width - indent.Length - columns.Left.Length - right.Length, 1);

        return indent + columns.Left + new string(' ', padding) + right;
    }

    private static string Compose(MixedLine mixed, PrinterConfig config)
    {
        var width = config.CharactersPerLine;
        var right = mixed.Right ?? "";

        var used = mixed.Segments.Sum(
            s => s.Text.Length * (s.Scale is TextScale.Wide or TextScale.Large ? 2 : 1));

        var padding = Math.Max(width - used - right.Length, 1);

        return string.Concat(mixed.Segments.Select(s => s.Text)) + new string(' ', padding) + right;
    }

    private SKBitmap DrawMonospace(
        string text, PrintAlign align, bool bold, TextScale scale, PrinterConfig config)
    {
        // Sized so CharactersPerLine actually fills the paper width, which is what makes the
        // preview's column alignment match the printer's.
        var glyphWidth = config.PaperWidthDots / (float)Math.Max(config.CharactersPerLine, 1);
        var widthMultiplier = scale is TextScale.Wide or TextScale.Large ? 2f : 1f;
        var heightMultiplier = scale is TextScale.Tall or TextScale.Large ? 2f : 1f;

        using var font = new SKFont(_rasterizer.MonospaceTypeface, glyphWidth * widthMultiplier / 0.6f);

        var height = (int)Math.Ceiling((font.Metrics.Descent - font.Metrics.Ascent) * heightMultiplier);
        var bitmap = new SKBitmap(
            new SKImageInfo(config.PaperWidthDots, Math.Max(height, 1), SKColorType.Rgba8888, SKAlphaType.Opaque));

        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        using var paint = new SKPaint
        {
            Color = SKColors.Black,
            IsAntialias = true,
            Style = bold ? SKPaintStyle.StrokeAndFill : SKPaintStyle.Fill,
            StrokeWidth = bold ? 1f : 0f
        };

        if (heightMultiplier > 1f)
        {
            canvas.Scale(1f, heightMultiplier);
        }

        var measured = font.MeasureText(text);
        var x = align switch
        {
            PrintAlign.Center => (config.PaperWidthDots - measured) / 2f,
            PrintAlign.Right => config.PaperWidthDots - measured,
            _ => 0f
        };

        canvas.DrawText(text, Math.Max(x, 0), -font.Metrics.Ascent, SKTextAlign.Left, font, paint);
        canvas.Flush();

        return bitmap;
    }

    private static int LineHeight(PrinterConfig config, TextScale scale)
    {
        var glyphWidth = config.PaperWidthDots / (float)Math.Max(config.CharactersPerLine, 1);
        var height = glyphWidth / 0.6f * 1.2f;

        return (int)Math.Ceiling(scale is TextScale.Tall or TextScale.Large ? height * 2 : height);
    }

    private static SKBitmap Empty(int width, int height)
    {
        var bitmap = new SKBitmap(
            new SKImageInfo(width, Math.Max(height, 1), SKColorType.Rgba8888, SKAlphaType.Opaque));

        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        canvas.Flush();

        return bitmap;
    }

    /// <summary>Unpacks a 1-bit raster back to pixels so the preview shows the thresholded result.</summary>
    private static SKBitmap? FromRaster(RasterImage? image)
    {
        if (image is not { } raster) return null;

        var width = raster.WidthBytes * 8;
        var bitmap = new SKBitmap(
            new SKImageInfo(width, Math.Max(raster.Height, 1), SKColorType.Rgba8888, SKAlphaType.Opaque));

        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        canvas.Flush();

        for (var y = 0; y < raster.Height; y++)
        {
            var rowStart = y * raster.WidthBytes;

            for (var x = 0; x < width; x++)
            {
                var bit = (raster.Data[rowStart + (x >> 3)] >> (7 - (x & 7))) & 1;

                if (bit == 1)
                {
                    bitmap.SetPixel(x, y, SKColors.Black);
                }
            }
        }

        return bitmap;
    }
}
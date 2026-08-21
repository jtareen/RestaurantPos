using System.Text;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// Turns a device-independent <see cref="PrintDocument"/> into the bytes one specific printer
/// wants, plus a plain-text rendering of the same thing for the file transport and the logs.
///
/// Every escape sequence in the app comes from <see cref="EscPos"/>; nothing here emits a raw
/// byte of its own.
/// </summary>
public sealed class EscPosRenderer
{
    private readonly IPrintRasterizer _rasterizer;

    public EscPosRenderer(IPrintRasterizer rasterizer) => _rasterizer = rasterizer;

    public (byte[] Payload, string PlainText) Render(PrintDocument document, PrinterConfig config)
    {
        var buffer = new MemoryStream();
        var text = new StringBuilder();

        Write(buffer, EscPos.Initialise);
        Write(buffer, EscPos.DefaultLineSpacing);

        foreach (var block in document.Blocks)
        {
            switch (block)
            {
                case TextLine line:
                    WriteText(buffer, text, line, config);
                    break;

                case Columns columns:
                    WriteColumns(buffer, text, columns, config);
                    break;

                case UrduLine urdu:
                    WriteRaster(
                        buffer,
                        _rasterizer.RenderUrdu(
                            urdu.Text, config.PaperWidthDots, urdu.Align, urdu.Bold, urdu.ScaleFactor));

                    text.AppendLine(Pad(urdu.Text, config.CharactersPerLine, urdu.Align));
                    break;

                case UrduColumns urduColumns:
                    WriteRaster(
                        buffer,
                        _rasterizer.RenderUrduColumns(
                            urduColumns.LabelUr, urduColumns.Value, config.PaperWidthDots,
                            urduColumns.Bold, urduColumns.ScaleFactor));

                    // Mirrored in the text file too: value left, label right, the same reading
                    // order the bitmap uses.
                    text.AppendLine(TwoColumn(
                        urduColumns.Value, urduColumns.LabelUr, config.CharactersPerLine));
                    break;

                case Raster raster:
                    WriteRaster(
                        buffer, _rasterizer.RenderImage(raster.ImageBytes, config.PaperWidthDots, raster.Align));

                    text.AppendLine("[logo]");
                    break;

                case Divider divider:
                    var rule = new string(divider.Character, config.CharactersPerLine);
                    WriteLine(buffer, rule);
                    text.AppendLine(rule);
                    break;

                case Blank blank:
                    buffer.Write(EscPos.Feed(blank.Lines));

                    for (var i = 0; i < blank.Lines; i++) text.AppendLine();
                    break;
            }
        }

        if (config.FeedLinesBeforeCut > 0)
        {
            buffer.Write(EscPos.Feed(config.FeedLinesBeforeCut));
        }

        if (config.Cut)
        {
            buffer.Write(EscPos.Cut());
        }

        if (config.OpenDrawer)
        {
            Write(buffer, EscPos.OpenDrawer);
        }

        return (buffer.ToArray(), text.ToString());
    }

    // ---- blocks ----

    private static void WriteText(MemoryStream buffer, StringBuilder text, TextLine line, PrinterConfig config)
    {
        buffer.Write(EscPos.Align(line.Align));
        buffer.Write(EscPos.Bold(line.Bold));
        buffer.Write(EscPos.Size(line.Scale));

        foreach (var wrapped in Wrap(line.Text, ColumnsFor(config, line.Scale)))
        {
            WriteLine(buffer, wrapped);
            text.AppendLine(Pad(wrapped, config.CharactersPerLine, line.Align));
        }

        Reset(buffer);
    }

    private static void WriteColumns(
        MemoryStream buffer, StringBuilder text, Columns columns, PrinterConfig config)
    {
        var width = ColumnsFor(config, columns.Scale);

        buffer.Write(EscPos.Align(PrintAlign.Left));
        buffer.Write(EscPos.Bold(columns.Bold));
        buffer.Write(EscPos.Size(columns.Scale));

        var right = columns.Right ?? "";
        var indent = new string(' ', Math.Clamp(columns.Indent, 0, 8));

        // One space minimum between the sides, so a long name never runs into its price.
        var leftWidth = Math.Max(width - right.Length - 1 - indent.Length, 1);
        var lines = Wrap(columns.Left, leftWidth).ToList();

        for (var i = 0; i < lines.Count; i++)
        {
            // The value sits on the first line and the name wraps underneath it, which reads
            // better on a narrow roll than hanging the price off the last line.
            var value = i == 0 ? right : "";
            var padding = Math.Max(width - indent.Length - lines[i].Length - value.Length, 1);
            var composed = indent + lines[i] + new string(' ', padding) + value;

            WriteLine(buffer, composed);
            text.AppendLine(composed);
        }

        Reset(buffer);
    }

    private static void WriteRaster(MemoryStream buffer, RasterImage? image)
    {
        if (image is not { } raster) return;

        buffer.Write(EscPos.Align(PrintAlign.Left));
        buffer.Write(EscPos.RasterHeader(raster.WidthBytes, raster.Height));
        buffer.Write(raster.Data);
        buffer.WriteByte(EscPos.Lf);
    }

    // ---- primitives ----

    private static void Reset(MemoryStream buffer)
    {
        buffer.Write(EscPos.Bold(false));
        buffer.Write(EscPos.Size(TextScale.Normal));
        buffer.Write(EscPos.Align(PrintAlign.Left));
    }

    private static int ColumnsFor(PrinterConfig config, TextScale scale) =>
        scale is TextScale.Wide or TextScale.Large
            ? Math.Max(config.CharactersPerLine / 2, 1)
            : config.CharactersPerLine;

    private static void WriteLine(MemoryStream buffer, string text)
    {
        // Anything outside ASCII is either Urdu, which travels as a raster, or an accent the
        // printer's ROM has no glyph for. '?' beats a random box character.
        buffer.Write(Encoding.ASCII.GetBytes(text));
        buffer.WriteByte(EscPos.Lf);
    }

    private static void Write(MemoryStream buffer, ReadOnlySpan<byte> bytes) => buffer.Write(bytes);

    private static string Pad(string text, int width, PrintAlign align)
    {
        if (text.Length >= width) return text;

        return align switch
        {
            PrintAlign.Center => new string(' ', (width - text.Length) / 2) + text,
            PrintAlign.Right => new string(' ', width - text.Length) + text,
            _ => text
        };
    }

    private static string TwoColumn(string left, string right, int width)
    {
        var padding = Math.Max(width - left.Length - right.Length, 1);

        return left + new string(' ', padding) + right;
    }

    /// <summary>
    /// Word wrap that falls back to a hard break for a single token longer than the line, so a
    /// run-on item name cannot silently lose its tail.
    /// </summary>
    private static IEnumerable<string> Wrap(string? text, int width)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield return "";
            yield break;
        }

        if (width <= 0)
        {
            yield return text;
            yield break;
        }

        var line = new StringBuilder();

        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = word;

            while (token.Length > width)
            {
                if (line.Length > 0)
                {
                    yield return line.ToString();
                    line.Clear();
                }

                yield return token[..width];
                token = token[width..];
            }

            if (line.Length == 0)
            {
                line.Append(token);
            }
            else if (line.Length + 1 + token.Length <= width)
            {
                line.Append(' ').Append(token);
            }
            else
            {
                yield return line.ToString();
                line.Clear();
                line.Append(token);
            }
        }

        yield return line.ToString();
    }
}
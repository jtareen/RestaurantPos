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
    /// <summary>
    /// Rows per raster command when a whole bill goes as one picture. Cheap printers have small
    /// receive buffers, and one command the height of a bill can overrun them and stall the head.
    /// </summary>
    private const int SheetBandRows = 128;

    private readonly IPrintRasterizer _rasterizer;
    private readonly BillSheetPainter _painter;

    public EscPosRenderer(IPrintRasterizer rasterizer, BillSheetPainter painter)
    {
        _rasterizer = rasterizer;
        _painter = painter;
    }

    public (byte[] Payload, string PlainText) Render(PrintDocument document, PrinterConfig config)
    {
        var buffer = new MemoryStream();
        var text = new StringBuilder();

        Write(buffer, EscPos.Initialise);
        Write(buffer, EscPos.DefaultLineSpacing);

        foreach (var block in document.Blocks)
        {
            WriteBlock(buffer, text, block, config);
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

    private void WriteBlock(MemoryStream buffer, StringBuilder text, PrintBlock block, PrinterConfig config)
    {
        switch (block)
        {
            case TextLine line:
                WriteText(buffer, text, line, config);
                break;

            case Columns columns:
                WriteColumns(buffer, text, columns, config);
                break;

            case MixedLine mixed:
                WriteMixed(buffer, text, mixed, config);
                break;

            case UrduRow urdu:
                WriteUrdu(buffer, text, urdu, config);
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

            case BillSheet sheet:
                WriteSheet(buffer, text, sheet, config);
                break;
        }
    }

    // ---- blocks ----

    /// <summary>
    /// The bill as one picture, or the text bill it replaces when the picture can't be drawn.
    /// </summary>
    private void WriteSheet(MemoryStream buffer, StringBuilder text, BillSheet sheet, PrinterConfig config)
    {
        var image = _painter.Paint(sheet.Model, sheet.Language, config.PaperWidthDots);

        if (image is not { } raster)
        {
            foreach (var block in sheet.Fallback) WriteBlock(buffer, text, block, config);
            return;
        }

        // Bands back to back with no line feed between them, which would print as a white gap.
        buffer.Write(EscPos.Align(PrintAlign.Left));

        for (var top = 0; top < raster.Height; top += SheetBandRows)
        {
            var rows = Math.Min(SheetBandRows, raster.Height - top);

            buffer.Write(EscPos.RasterHeader(raster.WidthBytes, rows));
            buffer.Write(raster.Data, top * raster.WidthBytes, rows * raster.WidthBytes);
        }

        buffer.WriteByte(EscPos.Lf);

        // The text file still comes from the text bill: same content, readable in Notepad. The
        // bytes it would have sent are thrown away.
        using var scratch = new MemoryStream();

        foreach (var block in sheet.Fallback) WriteBlock(scratch, text, block, config);
    }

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
        var indent = new string(' ', IndentChars(columns.Indent));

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

    /// <summary>
    /// Several sizes on one line. The printer changes size mid-line happily enough; the padding
    /// has to be counted here, in normal-width cells, because a Wide or Large glyph occupies two
    /// of them and nothing downstream knows that.
    /// </summary>
    private static void WriteMixed(
        MemoryStream buffer, StringBuilder text, MixedLine mixed, PrinterConfig config)
    {
        var width = config.CharactersPerLine;
        var right = mixed.Right ?? "";

        var used = mixed.Segments.Sum(s => s.Text.Length * Cells(s.Scale));
        var padding = Math.Max(width - used - right.Length, 1);

        buffer.Write(EscPos.Align(PrintAlign.Left));

        foreach (var segment in mixed.Segments)
        {
            buffer.Write(EscPos.Bold(segment.Bold));
            buffer.Write(EscPos.Size(segment.Scale));
            buffer.Write(Encoding.ASCII.GetBytes(segment.Text));
        }

        // Back to normal before the padding, or every space would be double width too and the
        // right-hand side would fall off the paper.
        buffer.Write(EscPos.Bold(false));
        buffer.Write(EscPos.Size(TextScale.Normal));

        WriteLine(buffer, new string(' ', padding) + right);
        Reset(buffer);

        text.AppendLine(
            string.Concat(mixed.Segments.Select(s => s.Text)) + new string(' ', padding) + right);
    }

    /// <summary>
    /// An Urdu row, or the same row in English when the raster could not be produced.
    ///
    /// The fallback is the whole point. A missing or unreadable font used to make Urdu lines
    /// disappear from the middle of an otherwise normal ticket, which reads as a software fault
    /// and loses food.
    /// </summary>
    private void WriteUrdu(
        MemoryStream buffer, StringBuilder text, UrduRow row, PrinterConfig config)
    {
        var indentDots = IndentChars(row.Indent) * CellWidthDots(config);

        var image = _rasterizer.RenderUrduRow(
            row.UrduText, row.LatinPrefix, row.LatinSuffix, row.Value,
            config.PaperWidthDots, indentDots, row.Bold, row.ScaleFactor);

        if (image is null)
        {
            WriteColumns(
                buffer,
                text,
                new Columns(
                    (row.LatinPrefix ?? "") + row.FallbackText + (row.LatinSuffix ?? ""),
                    row.Value ?? "",
                    row.Bold,
                    row.FallbackScale,
                    row.Indent),
                config);

            return;
        }

        WriteRaster(buffer, image);

        // The text file mirrors the reading order the bitmap uses, so a ticket recovered from
        // disk lines up with the paper it should have been.
        text.AppendLine(TwoColumn(
            new string(' ', IndentChars(row.Indent))
                + (row.LatinPrefix ?? "") + row.UrduText + (row.LatinSuffix ?? ""),
            row.Value ?? "",
            config.CharactersPerLine));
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

    private static int Cells(TextScale scale) => scale is TextScale.Wide or TextScale.Large ? 2 : 1;

    private static int ColumnsFor(PrinterConfig config, TextScale scale) =>
        Math.Max(config.CharactersPerLine / Cells(scale), 1);

    /// <summary>Indents are given in characters. Eight is already a third of a 58 mm roll.</summary>
    private static int IndentChars(int indent) => Math.Clamp(indent, 0, 8);

    private static int CellWidthDots(PrinterConfig config) =>
        config.PaperWidthDots / Math.Max(config.CharactersPerLine, 1);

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
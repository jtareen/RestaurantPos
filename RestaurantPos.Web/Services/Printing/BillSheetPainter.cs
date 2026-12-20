using System.Globalization;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// Draws the customer bill as one 1-bit picture at the printer's own resolution.
///
/// Presentation only, like the text builder it stands in for: every figure arrives computed on
/// the model, and this class only decides where it goes and how big it is. Sizes are in dots,
/// tuned for an 80 mm roll; narrower paper scales them down, and every column is measured
/// against the actual paper width, so a 58 mm printer gets the same bill, only narrower.
/// </summary>
public sealed class BillSheetPainter : IDisposable
{
    /// <summary>The recording bound. Far taller than any bill; the real height is measured.</summary>
    private const float MaxHeight = 60_000f;

    private readonly IPrintRasterizer _rasterizer;
    private readonly ILogger<BillSheetPainter> _logger;
    private readonly SKTypeface _regular;
    private readonly SKTypeface _bold;
    private readonly SKShaper? _urduShaper;

    public BillSheetPainter(
        IPrintRasterizer rasterizer,
        IPrinterConfigProvider config,
        ILogger<BillSheetPainter> logger)
    {
        _rasterizer = rasterizer;
        _logger = logger;

        var family = config.Fonts.BillFontFamily;

        // Loaded once, like the rasteriser's fonts. A missing face still draws a bill, just in
        // whatever Windows offers instead, so it is a warning rather than a failure.
        _regular = SKTypeface.FromFamilyName(family, SKFontStyle.Normal) ?? SKTypeface.Default;
        _bold = SKTypeface.FromFamilyName(family, SKFontStyle.Bold) ?? _regular;

        if (!string.Equals(_regular.FamilyName, family, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Bill font {Family} not found; bills will print in {Fallback} instead.",
                family, _regular.FamilyName);
        }

        // Its own shaper on the rasteriser's typeface, made once: building one per bill would
        // re-read the Nastaliq font on every print.
        if (rasterizer.IsUrduAvailable && rasterizer.UrduTypeface is { } urdu)
        {
            _urduShaper = new SKShaper(urdu);
        }
    }

    /// <summary>Null when the bill could not be drawn. The caller prints the text bill instead.</summary>
    public RasterImage? Paint(BillPrintModel model, PrintLanguageOptions language, int widthDots)
    {
        if (widthDots < 128) return null;

        try
        {
            // Outlives the recording: the picture refers to it until it is played back.
            using var logo = DecodeLogo(model.Logo, widthDots);

            using var recorder = new SKPictureRecorder();
            var canvas = recorder.BeginRecording(new SKRect(0, 0, widthDots, MaxHeight));

            float height;

            using (var sheet = new Sheet(this, canvas, widthDots))
            {
                sheet.Draw(model, language, logo);
                height = sheet.Y;
            }

            using var picture = recorder.EndRecording();

            using var bitmap = new SKBitmap(new SKImageInfo(
                widthDots, Math.Max((int)Math.Ceiling(height), 1), SKColorType.Rgba8888, SKAlphaType.Opaque));

            using (var target = new SKCanvas(bitmap))
            {
                target.Clear(SKColors.White);
                target.DrawPicture(picture);
                target.Flush();
            }

            return SkiaPrintRasterizer.Pack(bitmap);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to draw bill #{OrderNum}; printing the text bill instead", model.OrderNum);
            return null;
        }
    }

    /// <summary>Scaled down to the paper, never up, the same rule the text bill's logo follows.</summary>
    private SKBitmap? DecodeLogo(byte[]? bytes, int widthDots)
    {
        if (bytes is not { Length: > 0 }) return null;

        try
        {
            var source = SKBitmap.Decode(bytes);
            if (source is null || source.Width <= widthDots) return source;

            var height = Math.Max((int)Math.Round(source.Height * (widthDots / (double)source.Width)), 1);
            var resized = source.Resize(new SKImageInfo(widthDots, height), SKSamplingOptions.Default);

            if (resized is null) return source;

            source.Dispose();
            return resized;
        }
        catch (Exception ex)
        {
            // An unreadable logo leaves the bill without one, as it does on the text bill.
            _logger.LogWarning(ex, "Couldn't read the logo for the bill");
            return null;
        }
    }

    public void Dispose()
    {
        _urduShaper?.Dispose();

        if (!ReferenceEquals(_bold, _regular)) _bold.Dispose();
        _regular.Dispose();
    }

    /// <summary>One bill being drawn, top to bottom, with a cursor that only moves down.</summary>
    private sealed class Sheet : IDisposable
    {
        // Sizes in dots on an 80 mm roll. 22 dots is about the height of the printer's own font.
        private const float NameSize = 38f;
        private const float NameMinSize = 26f;
        private const float SmallSize = 20f;
        private const float BodySize = 22f;
        private const float NoteSize = 18f;
        private const float HeadingSize = 30f;
        private const float LocationSize = 24f;
        private const float BannerSize = 34f;
        private const float TotalSize = 32f;
        private const float HeaderBarSize = 20f;

        // Rule thicknesses stay in whole dots at every width: a thermal head cannot print half
        // of one, and a single dot fades on cheap paper.
        private const float SectionRule = 3f;
        private const float RowRule = 2f;
        private const float BannerRule = 4f;

        /// <summary>Second lines under a name are a step smaller than the name.</summary>
        private const float SecondaryUrduScale = 0.85f;

        private readonly BillSheetPainter _painter;
        private readonly SKCanvas _canvas;
        private readonly float _width;
        private readonly float _scale;
        private readonly float _inset;
        private readonly float _gap;
        private readonly SKPaint _ink = new() { Color = SKColors.Black, IsAntialias = true };
        private readonly SKPaint _paper = new() { Color = SKColors.White, IsAntialias = true };

        public Sheet(BillSheetPainter painter, SKCanvas canvas, int widthDots)
        {
            _painter = painter;
            _canvas = canvas;
            _width = widthDots;

            // A 58 mm roll is two thirds of an 80 mm one. Text shrinks less than that, because
            // it still has to be read; the columns absorb the rest.
            _scale = widthDots >= 500 ? 1f : 0.8f;
            _inset = Px(6);
            _gap = Px(10);
        }

        public float Y { get; private set; }

        public void Draw(BillPrintModel model, PrintLanguageOptions language, SKBitmap? logo)
        {
            Y = Px(4);

            if (logo is not null)
            {
                _canvas.DrawBitmap(
                    logo, new SKPoint(Math.Max((_width - logo.Width) / 2f, 0), Y), SKSamplingOptions.Default);

                Y += logo.Height + Px(8);
            }

            Header(model);
            Rule(SectionRule);
            Banner(model);
            Heading(model);
            Rule(SectionRule);
            Details(model);
            Space(6);
            Items(model, language);
            Totals(model);
            Footer(model);

            Y += Px(4);
        }

        // ---- sections ----

        private void Header(BillPrintModel model)
        {
            Fitted(model.RestaurantName, bold: true, Px(NameSize), Px(NameMinSize));

            using var small = NewFont(false, Px(SmallSize));

            if (!string.IsNullOrWhiteSpace(model.Address)) Text(model.Address!, small, PrintAlign.Center);
            if (!string.IsNullOrWhiteSpace(model.Phone)) Text(model.Phone!, small, PrintAlign.Center);
        }

        private void Banner(BillPrintModel model)
        {
            if (model.IsVoided)
            {
                using var banner = NewFont(true, Px(BannerSize));

                Rule(BannerRule);
                Text("*** VOIDED ***", banner, PrintAlign.Center);
                Rule(BannerRule);
            }
            else if (model.IsReprint)
            {
                using var bold = NewFont(true, Px(BodySize));

                Text("-- REPRINT --", bold, PrintAlign.Center);
                Rule(SectionRule);
            }
        }

        private void Heading(BillPrintModel model)
        {
            using var number = NewFont(true, Px(HeadingSize));
            using var small = NewFont(false, Px(SmallSize));
            using var place = NewFont(true, Px(LocationSize));

            Text($"Bill # {model.OrderNum}", number, PrintAlign.Center);

            if (!string.IsNullOrWhiteSpace(model.BusinessDateLabel))
            {
                Text(model.BusinessDateLabel, small, PrintAlign.Center);
            }

            var location = BillDocumentBuilder.LocationLine(model);
            if (location is not null) Text(location, place, PrintAlign.Center);
        }

        private void Details(BillPrintModel model)
        {
            using var body = NewFont(false, Px(BodySize));

            Columns($"Type: {model.OrderTypeLabel}", model.PrintedAtLocal.ToString("dd/MM/yy HH:mm"), body);
            Columns("Served by", model.TakenBy, body);
        }

        private void Items(BillPrintModel model, PrintLanguageOptions language)
        {
            using var body = NewFont(false, Px(BodySize));
            using var note = NewFont(false, Px(NoteSize));
            using var head = NewFont(true, Px(HeaderBarSize));

            // What is charged for, which is not what the kitchen made if some were cancelled: the
            // same two numbers the text bill prints as "rate x quantity". A voided line has none.
            var figures = model.Entries
                .Select(e => e.IsVoided
                    ? (Qty: "", Rate: "", Amount: "")
                    : (Qty: (e.Quantity - e.VoidedQuantity).ToString(CultureInfo.InvariantCulture),
                        Rate: PrintMoney.Amount(e.UnitPricePaisa),
                        Amount: PrintMoney.Amount(e.LineTotalPaisa)))
                .ToList();

            // The number columns are as wide as this bill's widest figure and no wider, so the
            // name column gets everything that is left.
            float Widest(string header, IEnumerable<string> values) =>
                Math.Max(head.MeasureText(header), values.Select(v => body.MeasureText(v)).DefaultIfEmpty(0f).Max());

            var qtyWidth = Widest("Qty", figures.Select(f => f.Qty));
            var rateWidth = Widest("Rate", figures.Select(f => f.Rate));
            var amountWidth = Widest("Amount", figures.Select(f => f.Amount));

            var itemX = _inset + qtyWidth + _gap;
            var amountRight = _width - _inset;
            var rateRight = amountRight - amountWidth - _gap;
            var itemWidth = Math.Max(rateRight - rateWidth - _gap - itemX, _width * 0.25f);

            // Header row, white on black.
            var barPadding = Px(5);
            var barHeight = head.Spacing + barPadding * 2;
            var barBaseline = Y + barPadding - head.Metrics.Ascent;

            _canvas.DrawRect(0, Y, _width, barHeight, _ink);
            DrawLeft("Qty", _inset, barBaseline, head, _paper);
            DrawLeft("Item", itemX, barBaseline, head, _paper);
            DrawRight("Rate", rateRight, barBaseline, head, _paper);
            DrawRight("Amount", amountRight, barBaseline, head, _paper);

            Y += barHeight;

            for (var i = 0; i < model.Entries.Count; i++)
            {
                var entry = model.Entries[i];
                var row = figures[i];

                var y = Y + Px(5);
                var baseline = ItemCell(entry, language, itemX, itemWidth, ref y, body, note);

                // The figures sit on the name's first line, wherever the name wraps to after it.
                DrawLeft(row.Qty, _inset, baseline, body, _ink);
                DrawRight(row.Rate, rateRight, baseline, body, _ink);
                DrawRight(row.Amount, amountRight, baseline, body, _ink);

                Y = y + Px(5);

                _canvas.DrawRect(0, Y, _width, RowRule, _ink);
                Y += RowRule;
            }
        }

        /// <summary>
        /// Everything that belongs in one row's Item column, in the order the text bill prints it.
        /// Returns the first line's baseline, for the figures beside it.
        /// </summary>
        private float ItemCell(
            BillPrintEntry entry,
            PrintLanguageOptions language,
            float x,
            float width,
            ref float y,
            SKFont body,
            SKFont note)
        {
            var urduPx = _painter._rasterizer.UrduPixelSize * _scale;

            var name = NameResolver.Resolve(
                entry.Name, entry.NameUr, entry.VariantName, entry.VariantNameUr, language);

            // Thermal printers have no strikethrough, so a voided line is marked in words and
            // carries nothing else, exactly as on the text bill.
            if (entry.IsVoided)
            {
                return Run(name.UrduText, name.LatinSuffix, name.English, null, "  [VOID]", x, width, ref y, body, urduPx);
            }

            var baseline = Run(name.UrduText, name.LatinSuffix, name.English, null, null, x, width, ref y, body, urduPx);

            var secondary = NameResolver.Secondary(name, entry.NameUr, entry.VariantNameUr, language);
            var indent = Px(8);

            if (secondary is not null)
            {
                Run(
                    name.UrduText is null ? secondary : null,
                    null,
                    name.UrduText is null ? entry.Name : secondary,
                    null, null, x + indent, width - indent, ref y, note, urduPx * SecondaryUrduScale);
            }

            foreach (var component in entry.Components)
            {
                var componentName = NameResolver.Resolve(
                    component.Name, component.NameUr, component.VariantName, component.VariantNameUr,
                    language);

                Run(
                    componentName.UrduText,
                    componentName.LatinSuffix,
                    componentName.English,
                    $"{component.Quantity} x ",
                    null,
                    x + indent * 2, width - indent * 2, ref y, note, urduPx * SecondaryUrduScale);
            }

            if (entry.VoidedQuantity > 0)
            {
                Run(null, null, $"({entry.VoidedQuantity} cancelled)", null, null, x, width, ref y, note, urduPx);
            }

            return baseline;
        }

        private void Totals(BillPrintModel model)
        {
            var rows = new List<(string Label, string Value)>
            {
                ("Subtotal", PrintMoney.Amount(model.SubtotalPaisa))
            };

            if (model.DiscountPaisa > 0)
            {
                rows.Add((model.DiscountLabel ?? "Discount", "-" + PrintMoney.Amount(model.DiscountPaisa)));
            }

            if (model.ServiceChargePaisa > 0)
            {
                rows.Add((model.ServiceChargeLabel ?? "Service charge", PrintMoney.Amount(model.ServiceChargePaisa)));
            }

            if (model.TaxPaisa > 0)
            {
                rows.Add((model.TaxLabel ?? "Tax", PrintMoney.Amount(model.TaxPaisa)));
            }

            // Printed even at zero, so the arithmetic is always visibly complete.
            rows.Add(("Rounding", "+" + PrintMoney.Amount(model.RoundingPaisa)));

            using var body = NewFont(false, Px(BodySize));
            using var total = NewFont(true, Px(TotalSize));

            var totalValue = PrintMoney.Amount(model.TotalPaisa);
            var valueRight = _width - _inset;
            var labelRight = valueRight - rows.Max(r => body.MeasureText(r.Value)) - _gap * 2;

            Y += Px(6);

            foreach (var (label, value) in rows)
            {
                var baseline = Y - body.Metrics.Ascent;

                DrawRight(label, labelRight, baseline, body, _ink);
                DrawRight(value, valueRight, baseline, body, _ink);

                Y += body.Spacing;
            }

            Rule(SectionRule);

            // Larger than the rows above, so its label steps left when its own figure needs room.
            var totalLabelRight = Math.Min(labelRight, valueRight - total.MeasureText(totalValue) - _gap * 2);
            var totalBaseline = Y - total.Metrics.Ascent;

            DrawRight("TOTAL", totalLabelRight, totalBaseline, total, _ink);
            DrawRight(totalValue, valueRight, totalBaseline, total, _ink);

            Y += total.Spacing;

            Rule(SectionRule);
        }

        private void Footer(BillPrintModel model)
        {
            using var body = NewFont(false, Px(BodySize));
            using var bold = NewFont(true, Px(BodySize));
            using var small = NewFont(false, Px(SmallSize));
            using var smallBold = NewFont(true, Px(SmallSize));

            Space(12);
            Text("Thank you", body, PrintAlign.Center);
            Space(10);
            Text(BillDocumentBuilder.DeveloperCredit, smallBold, PrintAlign.Center);
            Text(BillDocumentBuilder.DeveloperPhone, small, PrintAlign.Center);
            Text(BillDocumentBuilder.DeveloperSite, small, PrintAlign.Center);

            // Not a receipt yet, said where the eye lands after the total.
            if (model.IsProforma)
            {
                Space(10);
                Rule(SectionRule);
                Text("NOT A RECEIPT - BILL ONLY", bold, PrintAlign.Center);
                Rule(SectionRule);
            }
        }

        // ---- drawing ----

        /// <summary>
        /// One name, wrapped within its column: Urdu shaped when there is Urdu and a font to draw
        /// it in, otherwise the English text. Latin around the Urdu stays out of the shaped run,
        /// for the same reason it does on the text bill: no bidirectional text to get backwards.
        /// Returns the first line's baseline.
        /// </summary>
        private float Run(
            string? urdu,
            string? urduSuffix,
            string english,
            string? prefix,
            string? marker,
            float x,
            float width,
            ref float y,
            SKFont latin,
            float urduPx)
        {
            if (string.IsNullOrWhiteSpace(urdu)
                || _painter._urduShaper is null
                || _painter._rasterizer.UrduTypeface is null)
            {
                var first = 0f;
                var lines = Wrap((prefix ?? "") + english + (marker ?? ""), latin, width);

                for (var i = 0; i < lines.Count; i++)
                {
                    var baseline = y - latin.Metrics.Ascent;
                    if (i == 0) first = baseline;

                    DrawLeft(lines[i], x, baseline, latin, _ink);
                    y += latin.Spacing;
                }

                return first;
            }

            using var font = new SKFont(_painter._rasterizer.UrduTypeface, urduPx);

            var lead = prefix ?? "";
            var tail = (urduSuffix ?? "") + (marker ?? "");
            var leadWidth = lead.Length == 0 ? 0f : latin.MeasureText(lead);

            var urduLines = WrapShaped(urdu, font, Math.Max(width - leadWidth, urduPx), width);

            var padding = urduPx * 0.15f;
            var firstBaseline = 0f;
            var lastEnd = x;
            var lastBaseline = 0f;

            for (var i = 0; i < urduLines.Count; i++)
            {
                // Spaced by the ink each line really covers, never less than the Latin drawn on
                // its baseline needs.
                var (above, below) = InkExtent(urduLines[i], font);
                above = Math.Max(above, -latin.Metrics.Ascent);
                below = Math.Max(below, latin.Metrics.Descent);

                var baseline = y + padding + above;
                var lineX = x;

                if (i == 0)
                {
                    firstBaseline = baseline;

                    if (lead.Length > 0)
                    {
                        DrawLeft(lead, lineX, baseline, latin, _ink);
                        lineX += leadWidth;
                    }
                }

                _canvas.DrawShapedText(
                    _painter._urduShaper, urduLines[i], lineX, baseline, SKTextAlign.Left, font, _ink);

                lastEnd = lineX + MeasureShaped(urduLines[i], font);
                lastBaseline = baseline;
                y = baseline + below + padding;
            }

            if (tail.Length > 0)
            {
                // Beside the last line when it fits, otherwise on a line of its own.
                if (lastEnd + latin.MeasureText(tail) <= x + width)
                {
                    DrawLeft(tail, lastEnd, lastBaseline, latin, _ink);
                }
                else
                {
                    foreach (var line in Wrap(tail.Trim(), latin, width))
                    {
                        DrawLeft(line, x, y - latin.Metrics.Ascent, latin, _ink);
                        y += latin.Spacing;
                    }
                }
            }

            return firstBaseline;
        }

        private void Text(string text, SKFont font, PrintAlign align)
        {
            foreach (var line in Wrap(text, font, _width - _inset * 2))
            {
                var measured = font.MeasureText(line);
                var x = align switch
                {
                    PrintAlign.Center => (_width - measured) / 2f,
                    PrintAlign.Right => _width - _inset - measured,
                    _ => _inset
                };

                DrawLeft(line, Math.Max(x, 0), Y - font.Metrics.Ascent, font, _ink);
                Y += font.Spacing;
            }
        }

        /// <summary>Shrinks to keep a name on one line; past the smallest size, it wraps.</summary>
        private void Fitted(string text, bool bold, float size, float minSize)
        {
            var available = _width - _inset * 2;

            while (size > minSize)
            {
                using var trial = NewFont(bold, size);
                if (trial.MeasureText(text) <= available) break;

                size -= 1f;
            }

            using var font = NewFont(bold, Math.Max(size, minSize));
            Text(text, font, PrintAlign.Center);
        }

        /// <summary>Left text against a right-aligned value. The left side wraps; the value never does.</summary>
        private void Columns(string left, string right, SKFont font)
        {
            var rightWidth = font.MeasureText(right);
            var lines = Wrap(left, font, Math.Max(_width - _inset * 2 - rightWidth - _gap, _width * 0.3f));

            for (var i = 0; i < lines.Count; i++)
            {
                var baseline = Y - font.Metrics.Ascent;

                DrawLeft(lines[i], _inset, baseline, font, _ink);
                if (i == 0) DrawRight(right, _width - _inset, baseline, font, _ink);

                Y += font.Spacing;
            }
        }

        private void Rule(float thickness)
        {
            Y += Px(6);
            _canvas.DrawRect(0, Y, _width, thickness, _ink);
            Y += thickness + Px(6);
        }

        private void Space(float dots) => Y += Px(dots);

        private void DrawLeft(string text, float x, float baseline, SKFont font, SKPaint paint)
        {
            if (text.Length == 0) return;

            _canvas.DrawText(text, x, baseline, SKTextAlign.Left, font, paint);
        }

        private void DrawRight(string text, float right, float baseline, SKFont font, SKPaint paint)
        {
            if (text.Length == 0) return;

            _canvas.DrawText(text, Math.Max(right - font.MeasureText(text), 0), baseline, SKTextAlign.Left, font, paint);
        }

        private float Px(float dots) => dots * _scale;

        private SKFont NewFont(bool bold, float size) =>
            new(bold ? _painter._bold : _painter._regular, size) { Edging = SKFontEdging.Antialias };

        // ---- wrapping ----

        /// <summary>
        /// Word wrap measured in dots, with a hard break for a single word wider than the column,
        /// so a run-on name cannot lose its tail off the edge of the paper.
        /// </summary>
        private static List<string> Wrap(string text, SKFont font, float width)
        {
            var lines = new List<string>();
            var line = "";

            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var token = word;

                while (token.Length > 1 && font.MeasureText(token) > width)
                {
                    if (line.Length > 0)
                    {
                        lines.Add(line);
                        line = "";
                    }

                    var take = token.Length - 1;
                    while (take > 1 && font.MeasureText(token[..take]) > width) take--;

                    lines.Add(token[..take]);
                    token = token[take..];
                }

                var candidate = line.Length == 0 ? token : line + " " + token;

                if (line.Length == 0 || font.MeasureText(candidate) <= width)
                {
                    line = candidate;
                }
                else
                {
                    lines.Add(line);
                    line = token;
                }
            }

            if (line.Length > 0 || lines.Count == 0) lines.Add(line);

            return lines;
        }

        /// <summary>
        /// Greedy word wrap on the shaped run, as the rasteriser does it: Urdu glyph widths have
        /// nothing to do with string length. The first line can be narrower, when it shares its
        /// start with a Latin prefix.
        /// </summary>
        private List<string> WrapShaped(string text, SKFont font, float firstWidth, float laterWidth)
        {
            var lines = new List<string>();
            var current = "";

            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = current.Length == 0 ? word : current + " " + word;
                var limit = lines.Count == 0 ? firstWidth : laterWidth;

                if (current.Length == 0 || MeasureShaped(candidate, font) <= limit)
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

        /// <summary>
        /// How far a shaped line's ink reaches above and below its baseline. Nastaliq reports an
        /// ascent far taller than almost any word, and spacing rows by it leaves Urdu rows half
        /// empty. Measuring the glyphs where the shaper put them also catches the combinations
        /// that overshoot the reported metrics, so nothing collides with the row above.
        /// </summary>
        private (float Above, float Below) InkExtent(string text, SKFont font)
        {
            var result = _painter._urduShaper!.Shape(text, font);
            var count = Math.Min(result.Codepoints.Length, result.Points.Length);

            if (count == 0) return (-font.Metrics.Ascent, font.Metrics.Descent);

            var glyphs = new ushort[count];
            for (var i = 0; i < count; i++) glyphs[i] = (ushort)result.Codepoints[i];

            var widths = new float[count];
            var bounds = new SKRect[count];
            font.GetGlyphWidths(glyphs, widths, bounds, null);

            var top = 0f;
            var bottom = 0f;

            for (var i = 0; i < count; i++)
            {
                top = Math.Min(top, result.Points[i].Y + bounds[i].Top);
                bottom = Math.Max(bottom, result.Points[i].Y + bounds[i].Bottom);
            }

            return (-top, bottom);
        }

        private float MeasureShaped(string text, SKFont font)
        {
            if (_painter._urduShaper is null || string.IsNullOrEmpty(text)) return 0f;

            var result = _painter._urduShaper.Shape(text, font);

            return result.Points.Length == 0 ? 0f : result.Width;
        }

        public void Dispose()
        {
            _ink.Dispose();
            _paper.Dispose();
        }
    }
}

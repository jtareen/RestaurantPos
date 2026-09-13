namespace RestaurantPos.Web.Services.Printing;

public enum PrintAlign
{
    Left,
    Center,
    Right
}

public enum TextScale
{
    Normal,
    Wide,
    Tall,
    Large
}

/// <summary>
/// One instruction in a document. Deliberately device-independent: nothing here knows the paper
/// width, the dot density or the ESC/POS byte for anything. The renderer resolves all of that at
/// send time, which is what lets the same bill go to an 80 mm counter printer and a 58 mm
/// portable without the builder caring.
/// </summary>
public abstract record PrintBlock;

/// <summary>Latin text, sent as characters the printer's ROM already has.</summary>
public sealed record TextLine(
    string Text,
    PrintAlign Align = PrintAlign.Left,
    bool Bold = false,
    TextScale Scale = TextScale.Normal) : PrintBlock;

/// <summary>
/// Left text against a right-aligned value on one line — the shape every money row wants.
/// The left side wraps; the right side never does.
/// </summary>
public sealed record Columns(
    string Left,
    string Right,
    bool Bold = false,
    TextScale Scale = TextScale.Normal,
    int Indent = 0) : PrintBlock;

/// <summary>One run of Latin text inside a <see cref="MixedLine"/>, with its own size.</summary>
public sealed record TextSegment(string Text, TextScale Scale = TextScale.Normal, bool Bold = false);

/// <summary>
/// Several sizes on one physical line, with an optional right-aligned tail.
///
/// Exists for the bill header, where "Bill #5" has to be large enough to read across a counter
/// while the business date beside it stays ordinary text. ESC/POS is happy to change size
/// mid-line; what it cannot do is tell the renderer how wide the result is, so the padding is
/// worked out here in normal-width character cells — a Wide or Large glyph costs two.
/// </summary>
public sealed record MixedLine(IReadOnlyList<TextSegment> Segments, string? Right = null) : PrintBlock;

/// <summary>
/// One row whose name is Urdu, shaped and rasterised, with optional Latin text around it.
///
/// Nastaliq cannot be sent as characters — no thermal printer carries it in ROM — so the Urdu
/// run becomes a bitmap. The Latin parts are drawn into that same bitmap rather than emitted as
/// separate ESC/POS text, because a raster and a text line live in different coordinate systems
/// and cannot be aligned against each other.
///
/// Keeping the Latin parts as their own draw calls is also what keeps the shaping honest: a
/// quantity or an English variant name never enters the Urdu run, so there is no bidirectional
/// text to reorder and nothing for the shaper to get wrong.
/// </summary>
/// <param name="FallbackText">
/// What to print instead when the Urdu font is missing or the raster fails. Never null: a row
/// that cannot be drawn in Urdu prints in English rather than vanishing, which is the one
/// behaviour a kitchen ticket cannot do without.
/// </param>
public sealed record UrduRow(
    string UrduText,
    string FallbackText,
    string? LatinPrefix = null,
    string? LatinSuffix = null,
    string? Value = null,
    int Indent = 0,
    bool Bold = false,
    float ScaleFactor = 1f,
    TextScale FallbackScale = TextScale.Normal) : PrintBlock;

public sealed record Divider(char Character = '-') : PrintBlock;

public sealed record Blank(int Lines = 1) : PrintBlock;

/// <summary>An image — the logo. Scaled down to the paper width, never up.</summary>
public sealed record Raster(byte[] ImageBytes, PrintAlign Align = PrintAlign.Center) : PrintBlock;

/// <summary>A complete ticket. Built once, sent once, cheap enough to hold for a reprint.</summary>
public sealed class PrintDocument
{
    public PrintDocument(PrintRole role, string description, string fileSlug)
    {
        Role = role;
        Description = description;
        FileSlug = fileSlug;
    }

    public PrintRole Role { get; }

    /// <summary>Human-readable, for logs and for the "couldn't print X" snackbar.</summary>
    public string Description { get; }

    /// <summary>Filename stem when the job is written to disk. Keep it path-safe.</summary>
    public string FileSlug { get; }

    public List<PrintBlock> Blocks { get; } = [];

    public PrintDocument Text(
        string text,
        PrintAlign align = PrintAlign.Left,
        bool bold = false,
        TextScale scale = TextScale.Normal)
    {
        Blocks.Add(new TextLine(text, align, bold, scale));
        return this;
    }

    public PrintDocument Cols(
        string left,
        string right,
        bool bold = false,
        TextScale scale = TextScale.Normal,
        int indent = 0)
    {
        Blocks.Add(new Columns(left, right, bold, scale, indent));
        return this;
    }

    public PrintDocument Mixed(IReadOnlyList<TextSegment> segments, string? right = null)
    {
        Blocks.Add(new MixedLine(segments, right));
        return this;
    }

    /// <summary>
    /// Adds an Urdu row, or the English fallback when there is no Urdu name for this line. The
    /// caller never has to check: passing a null or blank <paramref name="urduText"/> is how a
    /// half-translated menu stays printable.
    /// </summary>
    public PrintDocument UrduRow(
        string? urduText,
        string fallbackText,
        string? latinPrefix = null,
        string? latinSuffix = null,
        string? value = null,
        int indent = 0,
        bool bold = false,
        float scaleFactor = 1f,
        TextScale fallbackScale = TextScale.Normal)
    {
        if (string.IsNullOrWhiteSpace(urduText))
        {
            return Cols(
                (latinPrefix ?? "") + fallbackText + (latinSuffix ?? ""),
                value ?? "",
                bold,
                fallbackScale,
                indent);
        }

        Blocks.Add(new UrduRow(
            urduText, fallbackText, latinPrefix, latinSuffix, value,
            indent, bold, scaleFactor, fallbackScale));

        return this;
    }

    public PrintDocument Rule(char character = '-')
    {
        Blocks.Add(new Divider(character));
        return this;
    }

    public PrintDocument Space(int lines = 1)
    {
        Blocks.Add(new Blank(lines));
        return this;
    }

    public PrintDocument Image(byte[]? bytes, PrintAlign align = PrintAlign.Center)
    {
        if (bytes is { Length: > 0 })
        {
            Blocks.Add(new Raster(bytes, align));
        }

        return this;
    }
}

/// <summary>
/// Printing never throws at the call site. A dead printer must not roll back a payment that has
/// already been taken, so the result is data the caller can surface and offer to retry.
/// </summary>
public readonly record struct PrintResult(bool Succeeded, string? Error = null)
{
    public static PrintResult Ok() => new(true);

    public static PrintResult Fail(string error) => new(false, error);
}
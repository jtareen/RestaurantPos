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

/// <summary>
/// Urdu text, shaped and rasterised. Its own block type so the decision lives in one place
/// instead of every builder having to remember that Nastaliq cannot be sent as characters.
/// </summary>
public sealed record UrduLine(
    string Text,
    PrintAlign Align = PrintAlign.Right,
    bool Bold = false,
    float ScaleFactor = 1f) : PrintBlock;

/// <summary>
/// An Urdu label against a numeric value, drawn as one full-width bitmap: label on the right,
/// value on the left, which is the correct reading order for an Urdu bill.
///
/// This exists because mixing a raster label with an ESC/POS text column cannot be aligned — the
/// two live in different coordinate systems. Drawing both into one image sidesteps that entirely
/// and is what makes a genuinely Urdu receipt possible rather than an English one with Urdu
/// item names bolted on.
/// </summary>
public sealed record UrduColumns(
    string LabelUr,
    string Value,
    bool Bold = false,
    float ScaleFactor = 1f) : PrintBlock;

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

    public PrintDocument Urdu(
        string? text,
        PrintAlign align = PrintAlign.Right,
        bool bold = false,
        float scaleFactor = 1f)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            Blocks.Add(new UrduLine(text, align, bold, scaleFactor));
        }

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

    public PrintDocument UrduCols(string labelUr, string value, bool bold = false, float scaleFactor = 1f)
    {
        Blocks.Add(new UrduColumns(labelUr, value, bold, scaleFactor));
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
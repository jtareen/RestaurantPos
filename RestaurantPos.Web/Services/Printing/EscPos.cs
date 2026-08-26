namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// The byte-level command set. Every escape sequence in the app lives here and nowhere else, so
/// a printer that wants a different cut command is a one-line change rather than a search.
///
/// Commands follow the Epson ESC/POS reference, which every Chinese 80 mm thermal printer sold
/// in Pakistan implements closely enough for this subset.
/// </summary>
internal static class EscPos
{
    public const byte Esc = 0x1B;
    public const byte Gs = 0x1D;
    public const byte Lf = 0x0A;

    /// <summary>ESC @ — clears any state a previous job left behind.</summary>
    public static ReadOnlySpan<byte> Initialise => [Esc, (byte)'@'];

    /// <summary>ESC 2 — default line spacing, in case the last job changed it.</summary>
    public static ReadOnlySpan<byte> DefaultLineSpacing => [Esc, (byte)'2'];

    /// <summary>
    /// DLE EOT 1 — real-time printer status. Answered ahead of anything queued, which is what makes
    /// it usable as an "is this actually a printer" probe during discovery.
    /// </summary>
    public static byte[] RealTimeStatus => [0x10, 0x04, 1];

    /// <summary>ESC a n</summary>
    public static byte[] Align(PrintAlign align) =>
    [
        Esc, (byte)'a', align switch
        {
            PrintAlign.Center => (byte)1,
            PrintAlign.Right => (byte)2,
            _ => (byte)0
        }
    ];

    /// <summary>ESC E n</summary>
    public static byte[] Bold(bool on) => [Esc, (byte)'E', (byte)(on ? 1 : 0)];

    /// <summary>
    /// GS ! n — the low nibble is height multiplier, the high nibble width, both zero-based.
    /// </summary>
    public static byte[] Size(TextScale scale) =>
    [
        Gs, (byte)'!', scale switch
        {
            TextScale.Wide => 0x10,
            TextScale.Tall => 0x01,
            TextScale.Large => 0x11,
            _ => 0x00
        }
    ];

    /// <summary>ESC d n</summary>
    public static byte[] Feed(int lines) => [Esc, (byte)'d', (byte)Math.Clamp(lines, 0, 255)];

    /// <summary>
    /// GS V m — 66 is a partial cut with a feed, which leaves the slip hanging by a few
    /// millimetres so it does not drop on the floor behind the counter.
    /// </summary>
    public static byte[] Cut(bool partial = true) => [Gs, (byte)'V', (byte)(partial ? 66 : 65), 0];

    /// <summary>ESC p m t1 t2 — pulse pin 2, the standard cash drawer kick.</summary>
    public static ReadOnlySpan<byte> OpenDrawer => [Esc, (byte)'p', 0, 25, 250];

    /// <summary>
    /// GS v 0 — raster bit image. Width is given in bytes, height in dots, and the data is packed
    /// MSB-first left to right, one row after another.
    /// </summary>
    public static byte[] RasterHeader(int widthBytes, int height) =>
    [
        Gs, (byte)'v', (byte)'0', 0,
        (byte)(widthBytes & 0xFF), (byte)((widthBytes >> 8) & 0xFF),
        (byte)(height & 0xFF), (byte)((height >> 8) & 0xFF)
    ];
}
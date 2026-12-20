using Microsoft.Extensions.Options;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>What a document is for. Roles are assigned to printers, not baked into documents.</summary>
public enum PrintRole
{
    Kot,
    Bill
}

public enum PrinterConnection
{
    /// <summary>ESC/POS over raw TCP. Covers the ethernet and WLAN interfaces on the same box.</summary>
    Network,

    /// <summary>USB, driven through the Windows spooler in RAW mode.</summary>
    Usb,

    /// <summary>Writes the job to disk instead of a printer. Development, and a paper-trail fallback.</summary>
    File
}

public enum PrintLanguage
{
    English,
    Urdu
}

/// <summary>
/// One configured printer. Nothing here is role-specific — the same physical machine can serve
/// both roles, which is the common single-printer counter setup, by having both role assignments
/// point at this one id.
/// </summary>
public sealed class PrinterConfig
{
    /// <summary>Stable key the role assignments reference. Survives a rename.</summary>
    public string Id { get; set; } = "";

    /// <summary>Shown in the printer picker on the settings page.</summary>
    public string Name { get; set; } = "";

    public PrinterConnection Connection { get; set; } = PrinterConnection.File;

    public bool Enabled { get; set; } = true;

    // ---- network ----

    /// <summary>
    /// Set when the printer was found on the local subnet. The durable identity for a network
    /// printer: DHCP can move the address, the MAC follows the box.
    /// </summary>
    public string? MacAddress { get; set; }

    public string? Host { get; set; }
    public int Port { get; set; } = 9100;

    /// <summary>
    /// Kept short deliberately. The default TCP connect timeout is long enough that a printer
    /// switched off at the wall reads as a frozen app to whoever is standing at the counter.
    /// </summary>
    public int ConnectTimeoutMs { get; set; } = 3000;

    public int SendTimeoutMs { get; set; } = 5000;

    // ---- usb ----

    /// <summary>
    /// Exact name as it appears in Windows "Printers &amp; scanners". The settings page will
    /// enumerate these rather than making anyone type it.
    /// </summary>
    public string? WindowsPrinterName { get; set; }

    // ---- file ----

    public string? Directory { get; set; }

    // ---- paper ----

    /// <summary>
    /// Printable width in dots. An 80 mm roll is 576; the 82.5 mm models are usually 576 as well
    /// but some expose 640. If the right margin looks wide on a test print, try 640 with 53
    /// characters. Font A is 12 dots wide, so the two numbers must stay in step.
    /// </summary>
    public int PaperWidthDots { get; set; } = 576;

    public int CharactersPerLine { get; set; } = 48;

    public int Copies { get; set; } = 1;

    public bool Cut { get; set; } = true;

    /// <summary>Paper has to clear the tear bar, or the cut lands mid-total.</summary>
    public int FeedLinesBeforeCut { get; set; } = 4;

    /// <summary>Off by default — this client does not use the drawer.</summary>
    public bool OpenDrawer { get; set; }
}

public sealed class PrintFontOptions
{
    /// <summary>
    /// Path, relative to the content root, of a font with Urdu coverage. Thermal printers carry
    /// no Nastaliq in ROM, so every Urdu line is shaped with HarfBuzz and sent as a bitmap.
    /// A missing file degrades to English-only rather than throwing — an English ticket beats
    /// no ticket.
    /// </summary>
    public string UrduFontPath { get; set; } = "wwwroot/fonts/NotoNastaliqUrdu-Regular.ttf";

    /// <summary>
    /// Nastaliq loses its joins fast when rasterised small. 22 pt at 203 dpi is about the floor
    /// for a cook reading at arm's length under kitchen light.
    /// </summary>
    public float UrduPointSize { get; set; } = 10f;

    /// <summary>Used for the numeric side of an Urdu two-column row, and for PNG previews.</summary>
    public string PreviewMonospaceFamily { get; set; } = "Consolas";

    /// <summary>
    /// The customer bill is drawn as one picture in a proportional face. Arial ships with every
    /// Windows install, so no font file has to travel with the app for it.
    /// </summary>
    public string BillFontFamily { get; set; } = "Arial";
}

public sealed class PrintPreviewOptions
{
    /// <summary>
    /// Renders each job to a PNG beside it. On by default while there is no hardware: it is the
    /// only way to see that the Urdu shaping actually worked before paper exists.
    /// </summary>
    public bool SavePng { get; set; } = true;

    public string Directory { get; set; } = @"C:\RestaurantPos\previews";
}

/// <summary>
/// The whole printing configuration. Bound from appsettings today; the settings page will write
/// the same shape to the database later, which is why every consumer goes through
/// <see cref="IPrinterConfigProvider"/> rather than reading IOptions directly.
/// </summary>
public sealed class PrintingOptions
{
    public const string SectionName = "Printing";

    public List<PrinterConfig> Printers { get; set; } = [];

    /// <summary>Id of the printer that gets kitchen tickets. Same id as <see cref="BillPrinterId"/> is fine.</summary>
    public string? KotPrinterId { get; set; }

    public string? BillPrinterId { get; set; }

    /// <summary>
    /// Kitchen station id to printer id. A kitchen missing from here prints on
    /// <see cref="KotPrinterId"/>, which is why an empty map is exactly how printing worked before
    /// kitchens had printers of their own.
    /// </summary>
    public Dictionary<int, string> KitchenPrinterIds { get; set; } = [];

    /// <summary>
    /// Which language leads on **item names**. Everything else on a ticket — labels, totals,
    /// banners, headers — is always English.
    ///
    /// An item with no Urdu name falls back to English regardless of this setting, so a
    /// half-translated menu still prints cleanly.
    /// </summary>
    public PrintLanguage KotLanguage { get; set; } = PrintLanguage.Urdu;

    public PrintLanguage BillLanguage { get; set; } = PrintLanguage.English;

    /// <summary>Prints the other language's name underneath. Off makes for a shorter ticket.</summary>
    public bool KotShowSecondaryLanguage { get; set; } = true;

    public bool BillShowSecondaryLanguage { get; set; } = true;

    public PrintFontOptions Fonts { get; set; } = new();

    public PrintPreviewOptions Preview { get; set; } = new();
}

/// <summary>
/// Resolves a role to a printer. One interface so the settings page can swap the source from
/// appsettings to a database table without touching anything that prints.
/// </summary>
public interface IPrinterConfigProvider
{
    /// <summary>Null when the role has no printer assigned, or the assigned one is missing.</summary>
    PrinterConfig? Resolve(PrintRole role);

    /// <summary>
    /// The printer for one kitchen's tickets. Null is the default kitchen. Anything without a
    /// usable printer of its own resolves the same as <see cref="PrintRole.Kot"/>.
    /// </summary>
    PrinterConfig? ForKitchen(int? kitchenStationId);

    IReadOnlyList<PrinterConfig> All();

    PrinterConfig? ById(string id);

    PrintLanguage LanguageFor(PrintRole role);

    bool ShowSecondaryLanguage(PrintRole role);

    PrintFontOptions Fonts { get; }

    PrintPreviewOptions Preview { get; }
}

public sealed class OptionsPrinterConfigProvider : IPrinterConfigProvider
{
    private readonly IOptionsMonitor<PrintingOptions> _options;

    public OptionsPrinterConfigProvider(IOptionsMonitor<PrintingOptions> options) => _options = options;

    private PrintingOptions Current => _options.CurrentValue;

    public PrintFontOptions Fonts => Current.Fonts;

    public PrintPreviewOptions Preview => Current.Preview;

    public IReadOnlyList<PrinterConfig> All() => Current.Printers;

    public PrinterConfig? ById(string id) =>
        Current.Printers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public PrinterConfig? Resolve(PrintRole role)
    {
        var id = role == PrintRole.Kot ? Current.KotPrinterId : Current.BillPrinterId;

        // Falling back to the only configured printer keeps a fresh install printing before
        // anyone has been through the settings page.
        if (string.IsNullOrWhiteSpace(id))
        {
            return Current.Printers.Count == 1 ? Current.Printers[0] : null;
        }

        return ById(id);
    }

    public PrinterConfig? ForKitchen(int? kitchenStationId)
    {
        if (kitchenStationId is { } kitchenId
            && Current.KitchenPrinterIds.TryGetValue(kitchenId, out var id)
            && ById(id) is { Enabled: true } assigned)
        {
            return assigned;
        }

        return Resolve(PrintRole.Kot);
    }

    public PrintLanguage LanguageFor(PrintRole role) =>
        role == PrintRole.Kot ? Current.KotLanguage : Current.BillLanguage;

    public bool ShowSecondaryLanguage(PrintRole role) =>
        role == PrintRole.Kot ? Current.KotShowSecondaryLanguage : Current.BillShowSecondaryLanguage;
}
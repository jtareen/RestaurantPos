using RestaurantPos.Web.Services.Printing.Discovery;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>One row on the settings page: a device the owner can point a role at.</summary>
public sealed record PrinterChoice
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required PrinterConnection Connection { get; init; }

    /// <summary>Where it physically is, in the owner's terms: a queue name or an address.</summary>
    public required string Where { get; init; }

    /// <summary>Found by the last scan. False means saved-but-not-found, which is worth showing.</summary>
    public required bool Online { get; init; }

    public bool InUse { get; init; }

    public bool IsPreview { get; init; }

    public bool LooksVirtual { get; init; }

    public bool AnsweredEscPos { get; init; }

    public string? MacAddress { get; init; }

    internal PrinterConfig? Saved { get; init; }

    internal DiscoveredPrinter? Device { get; init; }
}

/// <summary>What the page edits. Ids are <see cref="PrinterChoice.Id"/> values.</summary>
public sealed class PrinterSetupForm
{
    public string KotPrinterId { get; set; } = StoredPrinterConfigProvider.PreviewId;

    public string BillPrinterId { get; set; } = StoredPrinterConfigProvider.PreviewId;

    /// <summary>Kitchen id to printer id. A kitchen left out prints with the kitchen tickets.</summary>
    public Dictionary<int, string> KitchenPrinterIds { get; set; } = [];

    public PrintLanguage KotLanguage { get; set; } = PrintLanguage.Urdu;

    public PrintLanguage BillLanguage { get; set; } = PrintLanguage.English;

    public bool KotShowSecondaryLanguage { get; set; } = true;

    public bool BillShowSecondaryLanguage { get; set; } = true;
}

/// <summary>
/// Everything the settings page needs, so the page itself stays markup and event handlers.
///
/// The job it exists for: reconcile what was saved with what is actually plugged in right now.
/// The client has two identical printers, so the saved config cannot lean on model names — it
/// leans on the Windows queue name and the MAC, and re-derives the address every scan.
/// </summary>
public sealed class PrinterSetupService
{
    private readonly IPrinterDiscovery _discovery;
    private readonly PrintingSettingsStore _store;
    private readonly ILogger<PrinterSetupService> _logger;

    public PrinterSetupService(
        IPrinterDiscovery discovery, PrintingSettingsStore store, ILogger<PrinterSetupService> logger)
    {
        _discovery = discovery;
        _store = store;
        _logger = logger;
    }

    public PrinterSetupForm Form()
    {
        var settings = _store.Current;

        return new PrinterSetupForm
        {
            KotPrinterId = settings.KotPrinterId ?? StoredPrinterConfigProvider.PreviewId,
            BillPrinterId = settings.BillPrinterId ?? StoredPrinterConfigProvider.PreviewId,
            KitchenPrinterIds = new Dictionary<int, string>(settings.KitchenPrinterIds),
            KotLanguage = settings.KotLanguage,
            BillLanguage = settings.BillLanguage,
            KotShowSecondaryLanguage = settings.KotShowSecondaryLanguage,
            BillShowSecondaryLanguage = settings.BillShowSecondaryLanguage
        };
    }

    /// <summary>
    /// Saved printers and found devices, merged into one list. A saved printer that nothing
    /// answered for still appears, marked offline — silently dropping it would leave the owner
    /// staring at a role that lost its printer with no idea which one it was.
    /// </summary>
    public async Task<IReadOnlyList<PrinterChoice>> ChoicesAsync(
        bool scanNetwork = true, CancellationToken ct = default)
    {
        var settings = _store.Current;
        var choices = new Dictionary<string, PrinterChoice>(StringComparer.OrdinalIgnoreCase);

        foreach (var saved in settings.Printers)
        {
            choices[saved.Id] = FromSaved(saved);
        }

        foreach (var device in _discovery.Windows())
        {
            choices[device.Key] = Merge(choices.GetValueOrDefault(device.Key), device);
        }

        if (scanNetwork)
        {
            foreach (var device in await _discovery.NetworkAsync(ct: ct))
            {
                choices[device.Key] = Merge(choices.GetValueOrDefault(device.Key), device);
            }
        }

        var ordered = choices.Values
            .OrderByDescending(c => c.Online)
            .ThenBy(c => c.LooksVirtual)
            .ThenBy(c => c.Connection)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        // Always last, always available. This is the fallback when nothing is found and the
        // deliberate choice when a printer dies mid-service and the tickets still have to exist.
        ordered.Add(new PrinterChoice
        {
            Id = StoredPrinterConfigProvider.PreviewId,
            Name = StoredPrinterConfigProvider.PreviewPrinter.Name,
            Connection = PrinterConnection.File,
            Where = "Saved to disk as a file and a picture",
            Online = true,
            IsPreview = true
        });

        return ordered;
    }

    /// <summary>For a printer the scan cannot see — another subnet, or a blocked broadcast.</summary>
    public async Task<PrinterChoice?> AddByAddressAsync(
        string host, int port = 9100, CancellationToken ct = default)
    {
        var device = await _discovery.ProbeAsync(host.Trim(), port, ct);

        return device is null ? null : Merge(null, device);
    }

    /// <summary>
    /// A fresh, editable config for the chosen id: the saved one if there is one, otherwise built
    /// from the device with sensible paper defaults. Null for the preview, which has no settings.
    /// </summary>
    public PrinterConfig? ConfigFor(string id, IReadOnlyList<PrinterChoice> choices)
    {
        if (string.IsNullOrWhiteSpace(id) || id == StoredPrinterConfigProvider.PreviewId) return null;

        var choice = choices.FirstOrDefault(c => c.Id == id);
        if (choice is null) return null;

        var saved = choice.Saved;
        var device = choice.Device;

        return new PrinterConfig
        {
            Id = choice.Id,
            Name = choice.Name,
            Connection = choice.Connection,
            Enabled = saved?.Enabled ?? true,

            // Address and queue name always come from the live device when there is one. This is
            // the bit that lets the owner move a printer to another port or let DHCP move its IP
            // without the config going stale underneath him.
            Host = device?.Host ?? saved?.Host,
            Port = device?.Port ?? saved?.Port ?? 9100,
            WindowsPrinterName = device?.WindowsPrinterName ?? saved?.WindowsPrinterName,
            MacAddress = device?.MacAddress ?? saved?.MacAddress,

            Directory = saved?.Directory,
            ConnectTimeoutMs = saved?.ConnectTimeoutMs ?? 3000,
            SendTimeoutMs = saved?.SendTimeoutMs ?? 5000,

            PaperWidthDots = saved?.PaperWidthDots ?? 576,
            CharactersPerLine = saved?.CharactersPerLine ?? 48,
            Copies = saved?.Copies ?? 1,
            Cut = saved?.Cut ?? true,
            FeedLinesBeforeCut = saved?.FeedLinesBeforeCut ?? 4,
            OpenDrawer = saved?.OpenDrawer ?? false
        };
    }

    /// <summary>
    /// Writes the whole thing back. Only the printers a role points at are kept — the saved list
    /// is an assignment, not an inventory, and discovery rebuilds the inventory every time.
    /// Kitchen printers count as assignments too, so they survive a change to the other roles.
    /// </summary>
    public async Task SaveAsync(
        PrinterSetupForm form,
        PrinterConfig? kot,
        PrinterConfig? bill,
        IReadOnlyCollection<PrinterConfig>? kitchenPrinters = null,
        CancellationToken ct = default)
    {
        var settings = _store.Current;

        var printers = new List<PrinterConfig>();

        foreach (var config in new[] { kot, bill }.Concat(kitchenPrinters ?? []))
        {
            if (config is null) continue;
            if (printers.Any(p => string.Equals(p.Id, config.Id, StringComparison.OrdinalIgnoreCase))) continue;

            printers.Add(config);
        }

        settings.Printers = printers;

        settings.KotPrinterId = Assigned(form.KotPrinterId, printers);
        settings.BillPrinterId = Assigned(form.BillPrinterId, printers);

        // Only real choices are kept. "Same as kitchen tickets" is the absence of an entry, and
        // the form only carries kitchens that still exist, so deleted kitchens drop out here.
        // The preview is kept when chosen on purpose, unlike the roles, because leaving it out
        // would quietly send that kitchen to the kitchen-ticket printer instead.
        settings.KitchenPrinterIds = form.KitchenPrinterIds
            .Where(e => string.Equals(e.Value, StoredPrinterConfigProvider.PreviewId, StringComparison.OrdinalIgnoreCase)
                || Assigned(e.Value, printers) is not null)
            .ToDictionary(e => e.Key, e => e.Value);

        settings.KotLanguage = form.KotLanguage;
        settings.BillLanguage = form.BillLanguage;
        settings.KotShowSecondaryLanguage = form.KotShowSecondaryLanguage;
        settings.BillShowSecondaryLanguage = form.BillShowSecondaryLanguage;

        await _store.SaveAsync(settings, ct);

        _logger.LogInformation(
            "Printing settings saved. KOT -> {Kot}, bills -> {Bill}",
            settings.KotPrinterId ?? "preview", settings.BillPrinterId ?? "preview");
    }

    /// <summary>Null means the preview, which is the absence of an assignment rather than a printer.</summary>
    private static string? Assigned(string id, List<PrinterConfig> printers) =>
        printers.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ? id : null;

    private static PrinterChoice FromSaved(PrinterConfig saved) => new()
    {
        Id = saved.Id,
        Name = saved.Name,
        Connection = saved.Connection,
        Where = Where(saved.Connection, saved.WindowsPrinterName, saved.Host, saved.Port),
        Online = false,
        Saved = saved,
        MacAddress = saved.MacAddress
    };

    private static PrinterChoice Merge(PrinterChoice? existing, DiscoveredPrinter device) => new()
    {
        Id = device.Key,

        // A name the owner typed wins over the one Windows reports. Renaming both printers is how
        // he tells two identical machines apart, and a rescan must not undo that.
        Name = existing?.Saved?.Name is { Length: > 0 } named ? named : device.DisplayName,

        Connection = device.Connection,
        Where = Where(device.Connection, device.WindowsPrinterName, device.Host, device.Port),
        Online = true,
        LooksVirtual = device.LooksVirtual,
        AnsweredEscPos = device.AnsweredEscPos,
        MacAddress = device.MacAddress,
        Saved = existing?.Saved,
        Device = device
    };

    private static string Where(PrinterConnection connection, string? queue, string? host, int port) =>
        connection switch
        {
            PrinterConnection.Usb => $"Windows queue: {queue}",
            PrinterConnection.Network => $"{host}:{port}",
            _ => "Saved to disk"
        };
}
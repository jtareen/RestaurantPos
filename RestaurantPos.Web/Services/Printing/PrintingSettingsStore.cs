using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// Loads the printing settings once, keeps them in memory, and writes them back when the settings
/// page saves. Every ticket printed goes through <see cref="Current"/>, so this must not touch the
/// database on the print path.
///
/// Uses the context factory rather than a scoped context: the app registers
/// <c>AddDbContextFactory</c>, and this is a singleton with no scope of its own anyway.
/// </summary>
public sealed class PrintingSettingsStore
{
    private static readonly JsonSerializerOptions Serializer = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IDbContextFactory<AppDbContext> _contexts;
    private readonly IOptionsMonitor<PrintingOptions> _appsettings;
    private readonly ILogger<PrintingSettingsStore> _logger;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private volatile PrintingOptions? _cache;

    public PrintingSettingsStore(
        IDbContextFactory<AppDbContext> contexts,
        IOptionsMonitor<PrintingOptions> appsettings,
        ILogger<PrintingSettingsStore> logger)
    {
        _contexts = contexts;
        _appsettings = appsettings;
        _logger = logger;
    }

    /// <summary>
    /// Falls back to appsettings until <see cref="ReloadAsync"/> has run, so a print during startup
    /// still goes somewhere sensible rather than throwing.
    /// </summary>
    public PrintingOptions Current => _cache ?? WithDeploymentOptions(Clone(_appsettings.CurrentValue));

    /// <summary>Call once at startup, after the migration. Safe to call again at any time.</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateDbContextAsync(ct);

        var row = await db.PrintingSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Key == PrintingSettingsRecord.SingletonKey, ct);

        if (row is null)
        {
            // First run on an existing install: appsettings is the seed, so a machine that was
            // configured by hand keeps printing and the page opens on what it is already doing.
            _logger.LogInformation("No stored printing settings; seeding from appsettings");

            await SaveAsync(_appsettings.CurrentValue, ct);
            return;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<PrintingOptions>(row.Payload, Serializer)
                         ?? new PrintingOptions();

            _cache = WithDeploymentOptions(stored);
        }
        catch (JsonException ex)
        {
            // Never leave the app unable to print because a settings row went bad.
            _logger.LogError(ex, "Stored printing settings could not be read; using appsettings instead");

            _cache = WithDeploymentOptions(Clone(_appsettings.CurrentValue));
        }
    }

    public async Task SaveAsync(PrintingOptions options, CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct);

        try
        {
            await using var db = await _contexts.CreateDbContextAsync(ct);

            var payload = JsonSerializer.Serialize(options, Serializer);

            var row = await db.PrintingSettings
                .FirstOrDefaultAsync(r => r.Key == PrintingSettingsRecord.SingletonKey, ct);

            if (row is null)
            {
                db.Add(new PrintingSettingsRecord
                {
                    Key = PrintingSettingsRecord.SingletonKey,
                    Payload = payload,
                    UpdatedAtUtc = DateTime.UtcNow
                });
            }
            else
            {
                row.Payload = payload;
                row.UpdatedAtUtc = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(ct);

            // Cache a copy, not the caller's object: the settings page holds live references to
            // the configs it just saved and will keep editing them.
            _cache = WithDeploymentOptions(Clone(options));
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Font paths and the preview directory are deployment concerns, not owner settings — they stay
    /// in appsettings and are stitched back on after every load.
    /// </summary>
    private PrintingOptions WithDeploymentOptions(PrintingOptions options)
    {
        options.Fonts = _appsettings.CurrentValue.Fonts;
        options.Preview = _appsettings.CurrentValue.Preview;

        return options;
    }

    private static PrintingOptions Clone(PrintingOptions options) =>
        JsonSerializer.Deserialize<PrintingOptions>(JsonSerializer.Serialize(options, Serializer), Serializer)
        ?? new PrintingOptions();
}

/// <summary>
/// Replaces <c>OptionsPrinterConfigProvider</c>. Same interface, so nothing that prints changes —
/// which is what that interface was for.
///
/// The one behavioural difference: an unassigned or missing role resolves to the preview printer
/// rather than to null, so a ticket always lands somewhere. A shift where the owner never opened
/// the settings page produces a folder full of tickets, not a folder full of error toasts.
/// </summary>
public sealed class StoredPrinterConfigProvider : IPrinterConfigProvider
{
    public const string PreviewId = "preview";

    /// <summary>
    /// Not a device. Writes the ESC/POS bytes and a readable text file to disk, and the PNG preview
    /// alongside, which is the same thing development has been using all along.
    /// </summary>
    public static readonly PrinterConfig PreviewPrinter = new()
    {
        Id = PreviewId,
        Name = "Preview only (no printer)",
        Connection = PrinterConnection.File,
        Enabled = true,
        PaperWidthDots = 576,
        CharactersPerLine = 48,
        Copies = 1,
        Cut = false,
        FeedLinesBeforeCut = 0
    };

    private readonly PrintingSettingsStore _store;

    public StoredPrinterConfigProvider(PrintingSettingsStore store) => _store = store;

    private PrintingOptions Current => _store.Current;

    public PrintFontOptions Fonts => Current.Fonts;

    public PrintPreviewOptions Preview => Current.Preview;

    public IReadOnlyList<PrinterConfig> All() => Current.Printers;

    public PrinterConfig? ById(string id) =>
        string.Equals(id, PreviewId, StringComparison.OrdinalIgnoreCase)
            ? PreviewPrinter
            : Current.Printers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public PrinterConfig? Resolve(PrintRole role)
    {
        var id = role == PrintRole.Kot ? Current.KotPrinterId : Current.BillPrinterId;

        if (string.IsNullOrWhiteSpace(id)) return PreviewPrinter;

        // A saved printer that has since been deleted, or a queue that was uninstalled, reads the
        // same as never having chosen one.
        return ById(id!) ?? PreviewPrinter;
    }

    /// <summary>
    /// A kitchen's own printer, or the kitchen-ticket printer when it has none. A disabled own
    /// printer falls back too: skipping it would leave that kitchen with no ticket at all, which
    /// is worse than the ticket arriving at the main kitchen printer.
    /// </summary>
    public PrinterConfig? ForKitchen(int? kitchenStationId)
    {
        if (kitchenStationId is { } kitchenId
            && Current.KitchenPrinterIds.TryGetValue(kitchenId, out var id)
            && !string.IsNullOrWhiteSpace(id)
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
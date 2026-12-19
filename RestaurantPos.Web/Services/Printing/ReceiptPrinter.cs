using RestaurantPos.Web.Services.Printing.Transports;

namespace RestaurantPos.Web.Services.Printing;

public interface IReceiptPrinter
{
    /// <summary>
    /// Never throws. A dead printer must not roll back a status transition or a payment that has
    /// already been taken, so failure comes back as data the caller can surface and retry.
    /// </summary>
    Task<PrintResult> PrintAsync(PrintDocument document, CancellationToken ct = default);

    /// <summary>
    /// Same, on a printer the caller has already chosen rather than the one the document's role
    /// points at. How one kitchen's ticket reaches that kitchen's printer.
    /// </summary>
    Task<PrintResult> PrintAsync(PrintDocument document, PrinterConfig? config, CancellationToken ct = default);

    /// <summary>Prints an alignment slip. Wired to the test button on the settings page.</summary>
    Task<PrintResult> TestAsync(PrintRole role, CancellationToken ct = default);
}

public sealed class ReceiptPrinter : IReceiptPrinter
{
    private readonly IPrinterConfigProvider _config;
    private readonly EscPosRenderer _renderer;
    private readonly PrintPreviewRenderer _preview;
    private readonly IReadOnlyDictionary<PrinterConnection, IPrinterTransport> _transports;
    private readonly ILogger<ReceiptPrinter> _logger;

    public ReceiptPrinter(
        IPrinterConfigProvider config,
        EscPosRenderer renderer,
        PrintPreviewRenderer preview,
        IEnumerable<IPrinterTransport> transports,
        ILogger<ReceiptPrinter> logger)
    {
        _config = config;
        _renderer = renderer;
        _preview = preview;
        _logger = logger;

        // Last registration wins per connection kind, which lets a platform-specific transport
        // be swapped out in tests without unregistering anything.
        _transports = transports.ToDictionary(t => t.Connection, t => t);
    }

    public Task<PrintResult> PrintAsync(PrintDocument document, CancellationToken ct = default) =>
        PrintAsync(document, _config.Resolve(document.Role), ct);

    public async Task<PrintResult> PrintAsync(
        PrintDocument document, PrinterConfig? config, CancellationToken ct = default)
    {
        if (config is null)
        {
            var role = document.Role == PrintRole.Kot ? "kitchen" : "bill";
            return PrintResult.Fail($"No {role} printer is set up yet.");
        }

        if (!config.Enabled)
        {
            _logger.LogInformation(
                "Printer {Name} is disabled; skipped {Description}", config.Name, document.Description);

            return PrintResult.Ok();
        }

        if (!_transports.TryGetValue(config.Connection, out var transport))
        {
            return PrintResult.Fail($"{config.Name} uses a connection this machine can't drive.");
        }

        byte[] payload;
        string plainText;

        try
        {
            (payload, plainText) = _renderer.Render(document, config);
        }
        catch (Exception ex)
        {
            // A rendering bug must not look like a printer fault, or the owner spends the evening
            // power-cycling a printer that is working fine.
            _logger.LogError(ex, "Failed to build {Description}", document.Description);
            return PrintResult.Fail("Couldn't build that ticket.");
        }

        SavePreview(document, config);

        var job = new PrintJob(document, payload, plainText);

        for (var copy = 0; copy < Math.Max(config.Copies, 1); copy++)
        {
            var result = await transport.SendAsync(job, config, ct);

            if (!result.Succeeded)
            {
                await SaveToDiskAsync(job, config, ct);
                return result;
            }
        }

        return PrintResult.Ok();
    }

    public Task<PrintResult> TestAsync(PrintRole role, CancellationToken ct = default)
    {
        var document = new PrintDocument(role, $"{role} test print", $"test-{role.ToString().ToLowerInvariant()}")
            .Text("TEST PRINT", PrintAlign.Center, bold: true, scale: TextScale.Large)
            .Space()
            .Text(role == PrintRole.Kot ? "Kitchen ticket" : "Customer bill", PrintAlign.Center)
            .Text(DateTime.Now.ToString("dd MMM yyyy  HH:mm"), PrintAlign.Center)
            .Rule()
            .Cols("1 x Chicken Karahi (Half)", "1,250.00")

            // The Urdu sample is the point of this slip: it is how you confirm the font loaded
            // and shaped into joined Nastaliq before a real order depends on it.
            .UrduRow("چکن کڑاہی (ہاف)", "Chicken Karahi (Half)", value: "1 x 1,250.00")
            .Rule('=')
            .Cols("TOTAL", "1,250.00", bold: true, scale: TextScale.Tall)
            .Rule('=');

        return PrintAsync(document, ct);
    }

    /// <summary>
    /// The printer is dead, the order is not. Writing the job to disk means the evening is
    /// recoverable — the bytes can be replayed at a working printer, and the text file can be
    /// read off the screen in the meantime.
    ///
    /// Deliberately does not change what the caller is told: the ticket did not print, and the
    /// person at the counter needs to know that.
    /// </summary>
    private async Task SaveToDiskAsync(PrintJob job, PrinterConfig config, CancellationToken ct)
    {
        if (config.Connection == PrinterConnection.File) return;

        if (!_transports.TryGetValue(PrinterConnection.File, out var file)) return;

        try
        {
            var saved = await file.SendAsync(job, StoredPrinterConfigProvider.PreviewPrinter, ct);

            if (saved.Succeeded)
            {
                _logger.LogWarning(
                    "{Printer} failed; {Description} was written to disk instead",
                    config.Name, job.Document.Description);
            }
        }
        catch (Exception ex)
        {
            // A fallback that throws would turn one failed ticket into a failed request.
            _logger.LogError(ex, "Couldn't save {Description} to disk either", job.Document.Description);
        }
    }

    private void SavePreview(PrintDocument document, PrinterConfig config)
    {
        var options = _config.Preview;
        if (!options.SavePng) return;

        try
        {
            var png = _preview.Render(document, config);
            if (png is null) return;

            Directory.CreateDirectory(options.Directory);

            var name = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{document.FileSlug}.png";
            File.WriteAllBytes(Path.Combine(options.Directory, name), png);
        }
        catch (Exception ex)
        {
            // A preview is a convenience. It must never be the reason a ticket fails to print.
            _logger.LogWarning(ex, "Couldn't save a preview for {Description}", document.Description);
        }
    }
}
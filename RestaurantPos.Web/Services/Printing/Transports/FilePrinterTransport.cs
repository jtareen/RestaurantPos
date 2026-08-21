namespace RestaurantPos.Web.Services.Printing.Transports;

/// <summary>
/// Writes the job to disk instead of a printer.
///
/// This is the whole development story while there is no hardware — and it stays useful
/// afterwards as a fallback the owner can point a role at when a printer dies mid-service, so
/// the evening's tickets are at least recoverable rather than lost.
///
/// Two files per job: the raw ESC/POS bytes, which can be replayed at a real printer byte for
/// byte with <c>copy /b file.bin \\host\share</c>, and a plain-text rendering that opens in
/// Notepad. The text file carries Urdu as actual text rather than as the bitmap the printer
/// would get, which makes it readable but means it is not proof the rasteriser worked — the PNG
/// preview is what proves that.
/// </summary>
public sealed class FilePrinterTransport : IPrinterTransport
{
    private readonly ILogger<FilePrinterTransport> _logger;

    public FilePrinterTransport(ILogger<FilePrinterTransport> logger) => _logger = logger;

    public PrinterConnection Connection => PrinterConnection.File;

    public async Task<PrintResult> SendAsync(PrintJob job, PrinterConfig config, CancellationToken ct = default)
    {
        var directory = string.IsNullOrWhiteSpace(config.Directory)
            ? DefaultDirectoryFor(job.Document.Role)
            : config.Directory!;

        try
        {
            Directory.CreateDirectory(directory);

            // Timestamp to the millisecond plus the slug: two KOT batches for the same order in
            // the same second must not overwrite each other.
            var stem = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Sanitise(job.Document.FileSlug)}";

            await File.WriteAllBytesAsync(Path.Combine(directory, stem + ".bin"), job.Payload, ct);
            await File.WriteAllTextAsync(Path.Combine(directory, stem + ".txt"), job.PlainText, ct);

            _logger.LogInformation("Wrote {Description} to {Directory}", job.Document.Description, directory);

            return PrintResult.Ok();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write {Description} to {Directory}", job.Document.Description, directory);
            return PrintResult.Fail($"Couldn't write the ticket to {directory}.");
        }
    }

    public static string DefaultDirectoryFor(PrintRole role) =>
        role == PrintRole.Kot ? @"C:\RestaurantPos\tickets" : @"C:\RestaurantPos\bills";

    private static string Sanitise(string slug)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(slug.Select(c => invalid.Contains(c) ? '-' : c).ToArray());

        return cleaned.Length == 0 ? "ticket" : cleaned;
    }
}
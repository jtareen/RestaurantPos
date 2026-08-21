namespace RestaurantPos.Web.Services.Printing.Transports;

/// <summary>
/// A rendered job on its way to a printer. Carries the plain-text form alongside the ESC/POS
/// bytes so the file transport can write something a human can actually read.
/// </summary>
public sealed record PrintJob(PrintDocument Document, byte[] Payload, string PlainText);

/// <summary>
/// How bytes reach a printer. One implementation per <see cref="PrinterConnection"/>, resolved
/// by the connection kind on the printer's config — so adding, say, a Bluetooth transport later
/// touches nothing that builds documents.
/// </summary>
public interface IPrinterTransport
{
    PrinterConnection Connection { get; }

    Task<PrintResult> SendAsync(PrintJob job, PrinterConfig config, CancellationToken ct = default);
}
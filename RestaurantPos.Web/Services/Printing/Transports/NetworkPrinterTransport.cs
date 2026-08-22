using System.Net.Sockets;

namespace RestaurantPos.Web.Services.Printing.Transports;

/// <summary>
/// ESC/POS over raw TCP, port 9100. Covers both the ethernet and the WLAN interface on the
/// client's printer — from here they are the same thing, an IP address.
///
/// The whole job is written in one go. Streaming block by block down a live socket means a
/// network hiccup halfway leaves a half-printed ticket hanging out of the machine, which on a
/// kitchen printer is worse than nothing at all.
/// </summary>
public sealed class NetworkPrinterTransport : IPrinterTransport
{
    private readonly ILogger<NetworkPrinterTransport> _logger;

    public NetworkPrinterTransport(ILogger<NetworkPrinterTransport> logger) => _logger = logger;

    public PrinterConnection Connection => PrinterConnection.Network;

    public async Task<PrintResult> SendAsync(PrintJob job, PrinterConfig config, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.Host))
        {
            return PrintResult.Fail($"{config.Name} has no IP address configured.");
        }

        try
        {
            using var client = new TcpClient();
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);

            connectTimeout.CancelAfter(config.ConnectTimeoutMs);

            await client.ConnectAsync(config.Host, config.Port, connectTimeout.Token);

            client.SendTimeout = config.SendTimeoutMs;
            client.NoDelay = true;

            await using var stream = client.GetStream();

            using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sendTimeout.CancelAfter(config.SendTimeoutMs);

            await stream.WriteAsync(job.Payload, sendTimeout.Token);
            await stream.FlushAsync(sendTimeout.Token);

            return PrintResult.Ok();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "Printer {Name} at {Host}:{Port} timed out for {Description}",
                config.Name, config.Host, config.Port, job.Document.Description);

            return PrintResult.Fail($"{config.Name} didn't respond.");
        }
        catch (SocketException ex)
        {
            _logger.LogWarning(
                ex, "Printer {Name} at {Host}:{Port} unreachable", config.Name, config.Host, config.Port);

            return PrintResult.Fail($"Couldn't reach {config.Name} at {config.Host}.");
        }
    }
}
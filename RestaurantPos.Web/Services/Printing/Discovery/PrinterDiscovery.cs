using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RestaurantPos.Web.Services.Printing.Transports;

namespace RestaurantPos.Web.Services.Printing.Discovery;

/// <summary>
/// A device the app found, before anyone has decided what it is for. Discovery deliberately
/// knows nothing about roles — it answers "what is plugged in or reachable right now", and the
/// settings page is where that becomes a kitchen printer or a bill printer.
/// </summary>
public sealed record DiscoveredPrinter
{
    /// <summary>
    /// Stable identity, and the only thing a role assignment stores. Never the friendly name —
    /// two identical printers have the same model name and the owner will rename them anyway.
    ///
    /// <list type="bullet">
    ///   <item><c>usb:BC-85AC-2</c> — the Windows queue name, which survives a reboot and a re-plug.</item>
    ///   <item><c>net:00-11-22-33-44-55</c> — the MAC, so a printer that gets a new IP from DHCP
    ///         is still recognised as the same box.</item>
    ///   <item><c>net:192.168.1.50:9100</c> — fallback when ARP has nothing, e.g. across a router.</item>
    /// </list>
    /// </summary>
    public required string Key { get; init; }

    public required PrinterConnection Connection { get; init; }

    /// <summary>What Windows calls it, or the address. The owner can rename it on the page.</summary>
    public required string DisplayName { get; init; }

    public string? WindowsPrinterName { get; init; }

    public string? Host { get; init; }

    public int Port { get; init; } = 9100;

    /// <summary>Null off-subnet or on a non-Windows host. Present, it is the durable identity.</summary>
    public string? MacAddress { get; init; }

    /// <summary>
    /// The device answered a real-time status request, so it speaks ESC/POS rather than merely
    /// having port 9100 open. Best effort: plenty of working printers ignore the query.
    /// </summary>
    public bool AnsweredEscPos { get; init; }

    /// <summary>Print-to-PDF and friends. Listed, but sorted last and marked, never hidden.</summary>
    public bool LooksVirtual { get; init; }
}

public interface IPrinterDiscovery
{
    /// <summary>
    /// Every queue installed in Windows — USB, and any network printer that was installed with a
    /// driver. Fast enough to call on every page load.
    ///
    /// A USB printer with no driver installed cannot appear here, or anywhere: without a queue
    /// there is nothing to hand bytes to. That is a Windows install, not something the app can do.
    /// </summary>
    IReadOnlyList<DiscoveredPrinter> Windows();

    /// <summary>
    /// Sweeps the local subnet for anything listening on the raw-print port. This is how a printer
    /// on an ethernet cable is found without installing a driver for it first.
    /// </summary>
    Task<IReadOnlyList<DiscoveredPrinter>> NetworkAsync(int port = 9100, CancellationToken ct = default);

    /// <summary>One address, for the "add by IP" box and for the status dot on a saved printer.</summary>
    Task<DiscoveredPrinter?> ProbeAsync(string host, int port = 9100, CancellationToken ct = default);
}

public sealed class PrinterDiscovery : IPrinterDiscovery
{
    /// <summary>
    /// Short on purpose. A sweep runs while someone is watching a spinner, and a thermal printer
    /// on the same switch answers in single-digit milliseconds or not at all.
    /// </summary>
    private const int ProbeTimeoutMs = 400;

    private const int MaxParallelProbes = 128;

    /// <summary>Wider than this is not a shop network, and sweeping it would take minutes.</summary>
    private const uint MaxSubnetHosts = 1024;

    private static readonly string[] VirtualPrinterMarkers =
    [
        "Microsoft Print to PDF", "Microsoft XPS Document Writer", "OneNote", "Fax",
        "Adobe PDF", "Print to PDF", "PDFCreator"
    ];

    private readonly ILogger<PrinterDiscovery> _logger;

    public PrinterDiscovery(ILogger<PrinterDiscovery> logger) => _logger = logger;

    public IReadOnlyList<DiscoveredPrinter> Windows() =>
        WindowsUsbPrinterTransport.InstalledPrinters()
            .Select(name => new DiscoveredPrinter
            {
                Key = $"usb:{name}",
                Connection = PrinterConnection.Usb,
                DisplayName = name,
                WindowsPrinterName = name,
                LooksVirtual = VirtualPrinterMarkers.Any(
                    marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            })
            .OrderBy(p => p.LooksVirtual)
            .ThenBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    public async Task<IReadOnlyList<DiscoveredPrinter>> NetworkAsync(
        int port = 9100, CancellationToken ct = default)
    {
        var targets = LocalSubnetHosts().ToList();

        if (targets.Count == 0)
        {
            _logger.LogInformation("No sweepable IPv4 subnet found; skipping the network scan");
            return [];
        }

        var found = new ConcurrentBag<DiscoveredPrinter>();
        using var gate = new SemaphoreSlim(MaxParallelProbes);

        var probes = targets.Select(async address =>
        {
            await gate.WaitAsync(ct);

            try
            {
                var printer = await ProbeAsync(address.ToString(), port, ct);
                if (printer is not null) found.Add(printer);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(probes);

        return found
            .OrderBy(p => p.Host is null ? 0u : ToUInt32(IPAddress.Parse(p.Host)))
            .ToList();
    }

    public async Task<DiscoveredPrinter?> ProbeAsync(
        string host, int port = 9100, CancellationToken ct = default)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);

            timeout.CancelAfter(ProbeTimeoutMs);

            await client.ConnectAsync(host, port, timeout.Token);

            var answered = await AnswersStatusAsync(client, ct);
            var mac = MacAddressOf(host);

            return new DiscoveredPrinter
            {
                Key = mac is null ? $"net:{host}:{port}" : $"net:{mac}",
                Connection = PrinterConnection.Network,
                DisplayName = answered ? $"Thermal printer at {host}" : $"Device at {host}:{port}",
                Host = host,
                Port = port,
                MacAddress = mac,
                AnsweredEscPos = answered
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Refused, unreachable or out of time. All three mean "nothing here", and on a sweep
            // that is the answer for 250-odd addresses, so it is not worth a log line each.
            return null;
        }
    }

    /// <summary>
    /// DLE EOT 1 is answered immediately, ahead of anything queued, so it costs nothing and
    /// separates a printer from a random box with 9100 open. Silence is not a failure — some
    /// printers simply do not implement it — so the caller treats this as a hint, not a filter.
    /// </summary>
    private static async Task<bool> AnswersStatusAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProbeTimeoutMs);

            var stream = client.GetStream();

            await stream.WriteAsync(EscPos.RealTimeStatus, timeout.Token);
            await stream.FlushAsync(timeout.Token);

            var reply = new byte[1];

            return await stream.ReadAsync(reply, timeout.Token) == 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Every host address on every up, non-loopback IPv4 interface. Deduplicated, because a
    /// machine with wifi and ethernet on the same LAN would otherwise sweep it twice.
    /// </summary>
    private static IEnumerable<IPAddress> LocalSubnetHosts()
    {
        var seen = new HashSet<uint>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (unicast.IPv4Mask is null) continue;

                var self = ToUInt32(unicast.Address);
                var mask = ToUInt32(unicast.IPv4Mask);

                if (mask == 0) continue;

                var span = ~mask;
                if (span is 0 or > MaxSubnetHosts) continue;

                var network = self & mask;

                // 1..span-1: skip the network address and the broadcast address.
                for (var offset = 1u; offset < span; offset++)
                {
                    var candidate = network + offset;

                    if (candidate == self) continue;
                    if (!seen.Add(candidate)) continue;

                    yield return FromUInt32(candidate);
                }
            }
        }
    }

    private static uint ToUInt32(IPAddress address)
    {
        var bytes = address.GetAddressBytes();

        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private static IPAddress FromUInt32(uint value) =>
        new(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });

    /// <summary>
    /// The MAC behind an IP, from the ARP cache the probe just populated. Same-subnet only, which
    /// is exactly where the printers are. Null is fine — the key falls back to the address.
    /// </summary>
    private static string? MacAddressOf(string host)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!IPAddress.TryParse(host, out var address)) return null;
        if (address.AddressFamily != AddressFamily.InterNetwork) return null;

        try
        {
            var destination = BitConverter.ToInt32(address.GetAddressBytes(), 0);
            var buffer = new byte[6];
            var length = buffer.Length;

            if (SendARP(destination, 0, buffer, ref length) != 0 || length != 6) return null;

            return string.Join('-', buffer.Select(b => b.ToString("X2")));
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(int destination, int source, byte[] macAddress, ref int length);
}
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RestaurantPos.Web.Services.Printing.Transports;

/// <summary>
/// USB printing on Windows. There is no portable way to push raw ESC/POS at a USB printer, so
/// this goes through the spooler with the RAW datatype — which hands the bytes to the device
/// untouched rather than letting the driver try to render them as a page.
///
/// The printer must be installed in Windows. A "Generic / Text Only" driver is the usual choice;
/// the vendor driver also works because RAW bypasses it either way.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsUsbPrinterTransport : IPrinterTransport
{
    private readonly ILogger<WindowsUsbPrinterTransport> _logger;

    public WindowsUsbPrinterTransport(ILogger<WindowsUsbPrinterTransport> logger) => _logger = logger;

    public PrinterConnection Connection => PrinterConnection.Usb;

    public Task<PrintResult> SendAsync(PrintJob job, PrinterConfig config, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(PrintResult.Fail("USB printing is only supported on Windows."));
        }

        if (string.IsNullOrWhiteSpace(config.WindowsPrinterName))
        {
            return Task.FromResult(PrintResult.Fail($"{config.Name} has no Windows printer selected."));
        }

        try
        {
            // Synchronous by nature — the spooler API has no async form. It returns as soon as
            // the job is queued, not when paper comes out, so it does not block for long.
            var sent = SendToSpooler(config.WindowsPrinterName!, job.Payload, job.Document.Description);

            return Task.FromResult(
                sent
                    ? PrintResult.Ok()
                    : PrintResult.Fail($"Windows rejected the job for {config.Name}."));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "USB print to {Printer} failed", config.WindowsPrinterName);
            return Task.FromResult(PrintResult.Fail($"Couldn't print to {config.Name}."));
        }
    }

    /// <summary>
    /// Lists installed printers, for the picker on the settings page. Local and connected
    /// network queues both, which is what the owner sees in Windows.
    /// </summary>
    public static IReadOnlyList<string> InstalledPrinters()
    {
        if (!OperatingSystem.IsWindows()) return [];

        const int localAndConnections = 2 | 4;

        EnumPrinters(localAndConnections, null, 1, IntPtr.Zero, 0, out var needed, out _);

        if (needed == 0) return [];

        var buffer = Marshal.AllocHGlobal(needed);

        try
        {
            if (!EnumPrinters(localAndConnections, null, 1, buffer, needed, out _, out var count))
            {
                return [];
            }

            var names = new List<string>(count);
            var size = Marshal.SizeOf<PrinterInfo1>();

            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<PrinterInfo1>(buffer + i * size);

                if (info.pName is { Length: > 0 })
                {
                    names.Add(info.pName);
                }
            }

            return names;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool SendToSpooler(string printerName, byte[] bytes, string documentName)
    {
        if (!OpenPrinter(printerName, out var printer, IntPtr.Zero)) return false;

        var unmanaged = IntPtr.Zero;

        try
        {
            var info = new DocInfo1
            {
                pDocName = documentName,
                pOutputFile = null,

                // The whole point: RAW hands the bytes straight to the device.
                pDataType = "RAW"
            };

            if (StartDocPrinter(printer, 1, info) == 0) return false;

            try
            {
                if (!StartPagePrinter(printer)) return false;

                try
                {
                    unmanaged = Marshal.AllocHGlobal(bytes.Length);
                    Marshal.Copy(bytes, 0, unmanaged, bytes.Length);

                    return WritePrinter(printer, unmanaged, bytes.Length, out var written)
                        && written == bytes.Length;
                }
                finally
                {
                    EndPagePrinter(printer);
                }
            }
            finally
            {
                EndDocPrinter(printer);
            }
        }
        finally
        {
            if (unmanaged != IntPtr.Zero) Marshal.FreeHGlobal(unmanaged);
            ClosePrinter(printer);
        }
    }

    // ---- winspool ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class DocInfo1
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? pDocName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pOutputFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pDataType;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PrinterInfo1
    {
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string pDescription;
        [MarshalAs(UnmanagedType.LPWStr)] public string pName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pComment;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string printerName, out IntPtr printer, IntPtr defaults);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr printer);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int StartDocPrinter(IntPtr printer, int level, [In] DocInfo1 docInfo);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndDocPrinter(IntPtr printer);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool StartPagePrinter(IntPtr printer);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndPagePrinter(IntPtr printer);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool WritePrinter(IntPtr printer, IntPtr bytes, int count, out int written);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumPrinters(
        int flags, string? name, int level, IntPtr buffer, int size, out int needed, out int returned);
}
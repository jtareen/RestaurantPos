using RestaurantPos.Web.Services.Printing;

namespace RestaurantPos.Web.Services.Reports;

/// <summary>
/// Sends reports to the counter printer.
///
/// Thin on purpose. It exists so a page never touches <c>IReceiptPrinter</c> directly — the same
/// separation <c>OrderPrintService</c> keeps for bills and tickets — and so the failure path is
/// stated once: printing never throws at the call site, because a dead printer must not stop the
/// Owner reading the report on screen.
/// </summary>
public sealed class ReportPrintService(
    IReceiptPrinter printer,
    ILogger<ReportPrintService> logger)
{
    public async Task<PrintResult> PrintShoppingListAsync(
        IReadOnlyList<ShoppingRow> rows,
        string restaurantName,
        CancellationToken ct = default) =>
        await SendAsync(
            ShoppingListDocument.Build(rows, restaurantName, DateTime.Now),
            "shopping list",
            ct);

    public async Task<PrintResult> PrintDailyAsync(
        DailyReport report, CancellationToken ct = default) =>
        await SendAsync(
            DailyReportDocument.Build(report),
            $"day report for {report.BusinessDate:dd/MM/yyyy}",
            ct);

    /// <summary>
    /// One place where a dead printer stops being an exception and becomes a message. Reports
    /// are read on screen first and printed second, so failing to print must never take the page
    /// down with it.
    /// </summary>
    private async Task<PrintResult> SendAsync(
        PrintDocument document, string what, CancellationToken ct)
    {
        try
        {
            var result = await printer.PrintAsync(document, ct);

            if (!result.Succeeded)
            {
                logger.LogWarning("The {What} did not print: {Error}", what, result.Error);
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to print the {What}", what);
            return PrintResult.Fail("Couldn't reach the printer.");
        }
    }
}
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
    public async Task<PrintResult> PrintDailyAsync(DailyReport report, CancellationToken ct = default)
    {
        try
        {
            var result = await printer.PrintAsync(DailyReportDocument.Build(report), ct);

            if (!result.Succeeded)
            {
                logger.LogWarning(
                    "Day report for {Date} did not print: {Error}",
                    report.BusinessDate, result.Error);
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to print the day report for {Date}", report.BusinessDate);
            return PrintResult.Fail("Couldn't reach the printer.");
        }
    }
}
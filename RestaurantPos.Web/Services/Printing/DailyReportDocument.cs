using RestaurantPos.Web.Services.Reports;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// The day report as 80 mm paper.
///
/// Structural text only — no item names in Urdu, no language option. Every line here is a label
/// or a number, and a report is read by the person who runs the restaurant rather than handed to
/// a customer. That is also why it takes no <c>PrintLanguageOptions</c>: there is nothing on it
/// to translate.
///
/// Like the bill builder, this adds nothing up. Every figure arrives computed.
/// </summary>
public static class DailyReportDocument
{
    /// <summary>
    /// Paper is not a screen. Fifteen lines of items is about a hand's width of roll; past that
    /// the tail is noise and the total below it is what matters.
    /// </summary>
    private const int MaxItemLines = 15;

    private const int MaxWaiterLines = 12;

    public static PrintDocument Build(DailyReport report)
    {
        var document = new PrintDocument(
            // The bill printer: a day report belongs at the counter, same as the bills it sums.
            PrintRole.Bill,
            $"Day report {report.BusinessDate:dd/MM/yyyy}",
            $"day-report-{report.BusinessDate:yyyy-MM-dd}");

        WriteHeader(document, report);
        WriteSales(document, report);
        WriteSplit(document, report);
        WriteWaiters(document, report);
        WriteItems(document, report);
        WriteFoodCost(document, report);
        WriteMoneyOut(document, report);
        WriteDrawer(document, report);
        WriteFooter(document, report);

        return document;
    }

    private static void WriteHeader(PrintDocument document, DailyReport report)
    {
        document.Image(report.Logo);

        document.Text(report.RestaurantName, PrintAlign.Center, bold: true, scale: TextScale.Wide);

        if (!string.IsNullOrWhiteSpace(report.Address))
        {
            document.Text(report.Address!, PrintAlign.Center);
        }

        document
            .Rule()
            .Text("DAY REPORT", PrintAlign.Center, bold: true, scale: TextScale.Tall)
            .Text(report.BusinessDate.ToString("dddd, dd MMM yyyy"), PrintAlign.Center, bold: true);

        // An open day is a running total, not a close-off. Saying so stops yesterday's paper and
        // today's half-finished one being filed as the same kind of document.
        if (report.IsOpen)
        {
            document.Text("** DAY STILL OPEN **", PrintAlign.Center, bold: true);
        }

        document
            .Rule()
            .Cols("Opened", report.OpenedAtLocal.ToString("dd/MM HH:mm"))
            .Cols("Closed", report.ClosedAtLocal?.ToString("dd/MM HH:mm") ?? "—");

        if (!string.IsNullOrWhiteSpace(report.OpenedBy))
        {
            document.Cols("Opened by", report.OpenedBy!);
        }

        document.Cols("Printed", report.PrintedAtLocal.ToString("dd/MM/yy HH:mm"));
    }

    private static void WriteSales(PrintDocument document, DailyReport report)
    {
        document
            .Rule()
            .Text("SALES", PrintAlign.Center, bold: true)
            .Rule()
            .Cols("Orders", report.OrderCount.ToString())
            .Cols("Items sold", report.ItemsSoldCount.ToString())
            .Space()
            .Cols("Subtotal", PrintMoney.Amount(report.SubtotalPaisa));

        // Every line that moved the total gets printed, so the net visibly reconciles from the
        // subtotal rather than appearing from nowhere.
        if (report.DiscountPaisa > 0)
        {
            document.Cols("Discount", "-" + PrintMoney.Amount(report.DiscountPaisa));
        }

        if (report.ServiceChargePaisa > 0)
        {
            document.Cols("Service charge", PrintMoney.Amount(report.ServiceChargePaisa));
        }

        if (report.TaxPaisa > 0)
        {
            document.Cols("Tax", PrintMoney.Amount(report.TaxPaisa));
        }

        if (report.RoundingPaisa > 0)
        {
            document.Cols("Rounding", PrintMoney.Amount(report.RoundingPaisa));
        }

        document
            .Rule()
            .Cols("NET SALES", PrintMoney.Amount(report.NetPaisa), bold: true, scale: TextScale.Wide)
            .Rule()
            .Cols("Average order", PrintMoney.Amount(report.AverageOrderPaisa));

        // Cancelled and voided orders are absent from every figure above. Printed so their
        // absence is deliberate rather than something to be discovered later.
        if (report.CancelledCount > 0)
        {
            document.Cols("Cancelled orders", report.CancelledCount.ToString());
        }

        if (report.VoidedCount > 0)
        {
            document.Cols(
                $"Voided ({report.VoidedCount})",
                "-" + PrintMoney.Amount(report.VoidedPaisa));
        }
    }

    private static void WriteSplit(PrintDocument document, DailyReport report)
    {
        if (report.DineInCount == 0 && report.TakeAwayCount == 0) return;

        document
            .Rule()
            .Cols($"Dine-in ({report.DineInCount})", PrintMoney.Amount(report.DineInPaisa))
            .Cols($"Take-away ({report.TakeAwayCount})", PrintMoney.Amount(report.TakeAwayPaisa));
    }

    private static void WriteWaiters(PrintDocument document, DailyReport report)
    {
        if (report.Waiters.Count == 0) return;

        document
            .Rule()
            .Text("BY WAITER", PrintAlign.Center, bold: true)
            .Rule();

        foreach (var waiter in report.Waiters.Take(MaxWaiterLines))
        {
            document.Cols(
                $"{waiter.Name} ({waiter.OrderCount})",
                PrintMoney.Amount(waiter.AmountPaisa));
        }

        var rest = report.Waiters.Skip(MaxWaiterLines).ToList();

        if (rest.Count > 0)
        {
            document.Cols(
                $"+ {rest.Count} more",
                PrintMoney.Amount(rest.Sum(w => w.AmountPaisa)));
        }
    }

    private static void WriteItems(PrintDocument document, DailyReport report)
    {
        if (report.Items.Count == 0) return;

        document
            .Rule()
            .Text("BY ITEM", PrintAlign.Center, bold: true)
            .Rule();

        foreach (var item in report.Items.Take(MaxItemLines))
        {
            document.Cols($"{item.Quantity} x {item.Name}", PrintMoney.Amount(item.AmountPaisa));
        }

        var rest = report.Items.Skip(MaxItemLines).ToList();

        // The tail is rolled into one line rather than dropped, so the section still sums to net.
        if (rest.Count > 0)
        {
            document.Cols(
                $"+ {rest.Count} more items",
                PrintMoney.Amount(rest.Sum(i => i.AmountPaisa)));
        }
    }

    private static void WriteFoodCost(PrintDocument document, DailyReport report)
    {
        document.Rule();

        if (!report.HasFoodCost)
        {
            document.Cols("Food cost", "not recorded");
            return;
        }

        document.Cols("Food cost", PrintMoney.Amount(report.FoodCostPaisa));

        if (report.MarginPercent is int margin)
        {
            document.Cols("Gross margin", $"{margin}%");
        }
    }

    private static void WriteMoneyOut(PrintDocument document, DailyReport report)
    {
        if (!report.HasMoneyOut) return;

        document
            .Rule()
            .Text("MONEY OUT", PrintAlign.Center, bold: true)
            .Rule();

        foreach (var expense in report.Expenses)
        {
            document.Cols(expense.Category, PrintMoney.Amount(expense.PaidPaisa));

            // Entered but not yet paid. It is not cash out today, and folding it in would make
            // the drawer figure wrong.
            if (expense.UnpaidPaisa > 0)
            {
                document.Cols("  unpaid", PrintMoney.Amount(expense.UnpaidPaisa), indent: 1);
            }
        }

        foreach (var payment in report.SupplierPayments)
        {
            document.Cols($"Paid {payment.Supplier}", PrintMoney.Amount(payment.AmountPaisa));
        }

        if (report.CashOutPaisa > 0)
        {
            document
                .Rule()
                .Cols("CASH OUT", PrintMoney.Amount(report.CashOutPaisa), bold: true);
        }

        // Bills received today. Listed apart from cash on purpose: a credit purchase is money
        // owed, not money that left the drawer, and adding the two is the single easiest way to
        // make a day's figures wrong.
        if (report.Purchases.Count > 0)
        {
            document
                .Space()
                .Text("Stock bought today (not cash)", PrintAlign.Left, bold: true);

            foreach (var purchase in report.Purchases)
            {
                document.Cols(
                    $"{purchase.PurchaseNo} {purchase.Supplier}",
                    PrintMoney.Amount(purchase.TotalPaisa));
            }

            document.Cols("Total bought", PrintMoney.Amount(report.PurchasesPaisa));
        }
    }

    private static void WriteDrawer(PrintDocument document, DailyReport report)
    {
        document
            .Rule('=')
            .Cols("Sales", PrintMoney.Amount(report.NetPaisa))
            .Cols("Less cash out", "-" + PrintMoney.Amount(report.CashOutPaisa))
            .Cols(
                "EXPECTED IN DRAWER",
                PrintMoney.Amount(report.ExpectedInDrawerPaisa),
                bold: true,
                scale: TextScale.Wide)
            .Rule('=');

        // Said plainly rather than left for someone to work out when the count is short. An
        // order carries no payment method, so a card sale counts here as money in.
        document.Text("Assumes every sale was cash.", PrintAlign.Center);
    }

    private static void WriteFooter(PrintDocument document, DailyReport report)
    {
        document
            .Space()
            // Everything on the paper belongs to this session: sales taken in it, and money out
            // entered during it.
            .Text($"Covers {report.OpenedAtLocal:dd/MM HH:mm} to", PrintAlign.Center)
            .Text(
                report.ClosedAtLocal is DateTime closed
                    ? $"{closed:dd/MM HH:mm}."
                    : $"{report.PrintedAtLocal:dd/MM HH:mm} (day open).",
                PrintAlign.Center)
            .Space(3);
    }
}
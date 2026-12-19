using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// The settlement slip as 80 mm paper: the waiter's and the owner's record of the cash that
/// changed hands.
///
/// Lists only the orders actually marked paid, so the total at the bottom is always the cash that
/// should be in the owner's hand. Anything that could not be settled is listed apart, outside the
/// total, so nobody has to remember it.
/// </summary>
public static class SettlementSlipDocument
{
    public static PrintDocument Build(SettlementSlip slip)
    {
        var outcome = slip.Outcome;

        var document = new PrintDocument(
            // The bill printer: settlement happens at the counter, like the bills it closes.
            PrintRole.Bill,
            $"Settlement slip for {outcome.Name}",
            $"settlement-{outcome.SettledAtLocal:yyyy-MM-dd-HHmmss}");

        document.Text(slip.RestaurantName, PrintAlign.Center, bold: true, scale: TextScale.Wide);

        if (!string.IsNullOrWhiteSpace(slip.Address))
        {
            document.Text(slip.Address!, PrintAlign.Center);
        }

        document
            .Rule()
            .Text("SETTLEMENT", PrintAlign.Center, bold: true, scale: TextScale.Tall)
            .Text(outcome.Name, PrintAlign.Center, bold: true)
            .Rule()
            .Cols("Business day", outcome.BusinessDate.ToString("dd/MM/yyyy"))
            .Cols("Settled", outcome.SettledAtLocal.ToString("dd/MM/yy HH:mm"));

        if (!string.IsNullOrWhiteSpace(outcome.ReceivedBy))
        {
            document.Cols("Received by", outcome.ReceivedBy);
        }

        document
            .Rule()
            .Text("ORDERS", PrintAlign.Center, bold: true)
            .Rule();

        foreach (var order in outcome.Settled)
        {
            document.Cols(OrderLabel(order), PrintMoney.Amount(order.TotalPaisa));
        }

        document
            .Rule('=')
            .Cols(
                "TOTAL COLLECTED",
                PrintMoney.Amount(outcome.CollectedPaisa),
                bold: true,
                scale: TextScale.Wide)
            .Rule('=')
            .Cols("Orders", outcome.Settled.Count.ToString())
            .Text("Paid in cash.", PrintAlign.Center);

        if (outcome.Failed.Count > 0)
        {
            document
                .Space()
                .Text("Not settled (not in the total)", PrintAlign.Left, bold: true);

            foreach (var failure in outcome.Failed)
            {
                document.Cols(OrderLabel(failure.Order), PrintMoney.Amount(failure.Order.TotalPaisa));
            }
        }

        document
            .Space(2)
            .Text("Waiter: ____________________")
            .Space()
            .Text("Owner:  ____________________")
            .Space(3);

        return document;
    }

    private static string OrderLabel(SettlementOrderRow order) =>
        $"#{order.OrderNum} {order.CreatedAtUtc.ToLocalTime():HH:mm} {order.PlacementLabel}";
}

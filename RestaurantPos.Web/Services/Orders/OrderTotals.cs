using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// The one place an order total is computed.
///
/// Two screens computing a total independently is how a POS ends up printing a bill that
/// disagrees with its own daily report, so every caller — cart, bill dialog, receipt, reports —
/// goes through here. The order of operations is fixed and is not re-derived anywhere:
///
/// <code>
/// subtotal -> discount -> service charge -> tax -> round up -> total
/// </code>
///
/// Integer paisa throughout. Percentages round half-up; the final total rounds **up** to the
/// next whole rupee, once, at the end.
/// </summary>
public static class OrderTotals
{
    public readonly record struct Input(
        int SubtotalPaisa,
        ChargeType DiscountType,
        decimal? DiscountRate,
        int DiscountAmountPaisa,
        ChargeType ServiceChargeType,
        decimal? ServiceChargeRate,
        int ServiceChargeAmountPaisa,
        ChargeType TaxType,
        decimal? TaxRate,
        int TaxAmountPaisa);

    public readonly record struct Result(
        int SubtotalPaisa,
        int DiscountPaisa,
        int ServiceChargePaisa,
        int TaxPaisa,
        int RoundingAdjustmentPaisa,
        int TotalPaisa);

    public static Result Compute(Input input)
    {
        var subtotal = Math.Max(input.SubtotalPaisa, 0);

        // Discount is per order, never per line, and can never exceed the subtotal — the check
        // constraint says so too, but a clamp here means the user sees a sane number rather
        // than a database exception.
        var discount = Math.Clamp(
            Charge(input.DiscountType, input.DiscountRate, input.DiscountAmountPaisa, subtotal),
            0, subtotal);

        var baseAmount = subtotal - discount;

        var service = Charge(
            input.ServiceChargeType, input.ServiceChargeRate, input.ServiceChargeAmountPaisa, baseAmount);

        // Tax applies on top of the service charge, matching how it is presented on the bill.
        var tax = Charge(
            input.TaxType, input.TaxRate, input.TaxAmountPaisa, baseAmount + service);

        var gross = baseAmount + service + tax;

        // Round last, and only once. Never the subtotal, service charge or tax individually —
        // that compounds error and makes the printed bill fail to add up in front of the
        // customer. Never round the tax figure itself either; tax is reported on its true
        // amount and the adjustment is a separate line applied afterwards.
        var rounding = (100 - gross % 100) % 100;

        return new Result(subtotal, discount, service, tax, rounding, gross + rounding);
    }

    /// <summary>
    /// Recomputes an order in place from its own snapshotted rates.
    ///
    /// For <see cref="ChargeType.Amount"/> the fixed figure lives in the computed column itself —
    /// there is no separate "requested amount" column, and for a fixed charge the two are the
    /// same number by definition. Reading it back is therefore stable across any number of
    /// recomputes.
    /// </summary>
    public static Result Apply(CustomerOrder order, int subtotalPaisa)
    {
        var result = Compute(new Input(
            subtotalPaisa,
            order.DiscountType, order.DiscountRate, order.DiscountPaisa,
            order.ServiceChargeType, order.ServiceChargeRate, order.ServiceChargePaisa,
            order.TaxType, order.TaxRate, order.TaxPaisa));

        order.SubtotalPaisa = result.SubtotalPaisa;
        order.DiscountPaisa = result.DiscountPaisa;
        order.ServiceChargePaisa = result.ServiceChargePaisa;
        order.TaxPaisa = result.TaxPaisa;
        order.RoundingAdjustmentPaisa = result.RoundingAdjustmentPaisa;
        order.TotalPaisa = result.TotalPaisa;

        return result;
    }

    /// <summary>
    /// Sums the billable lines: voided rows excluded, deal components excluded because they are
    /// zero-priced children already represented by their header's bundle price.
    ///
    /// Filtered on line type rather than on <c>ParentOrderItemId</c>: a component that has not
    /// been saved yet still has a null parent id in memory, so the FK is not a reliable test
    /// until EF has assigned it.
    /// </summary>
    public static int Subtotal(IEnumerable<OrderItem> lines) =>
        lines
            .Where(l => l.LineType != LineType.DealComponent && !l.IsVoided)
            .Sum(Billable);

    /// <summary>
    /// What a line actually charges for. <c>TotalPricePaisa</c> stays as ordered — it is the
    /// ledger's record of what was sent to the kitchen — so the cancelled units come off here
    /// rather than by rewriting the row.
    /// </summary>
    public static int Billable(OrderItem line) =>
        line.IsVoided ? 0 : line.UnitPricePaisa * (line.Quantity - line.VoidedQuantity);

    private static int Charge(ChargeType type, decimal? rate, int amountPaisa, int basePaisa) =>
        type switch
        {
            ChargeType.Percent => RoundHalfUp(basePaisa * (rate ?? 0m) / 100m),
            ChargeType.Amount => Math.Max(amountPaisa, 0),
            _ => 0
        };

    private static int RoundHalfUp(decimal value) =>
        (int)decimal.Round(value, 0, MidpointRounding.AwayFromZero);
}
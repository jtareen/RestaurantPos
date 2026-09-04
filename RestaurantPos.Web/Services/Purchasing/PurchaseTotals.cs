using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>
/// The one place a purchase total is computed. <c>OrderTotals</c> for the buying side.
///
/// The order of operations is fixed and is not re-derived anywhere:
///
/// <code>
/// subtotal -> discount -> tax -> other charges -> total
/// </code>
///
/// Integer paisa throughout, percentages round half-up. Unlike a customer bill there is **no
/// rounding to whole rupees**: a supplier's invoice says what it says, and quietly adding
/// eighty paisa to it would make the Owner's total disagree with the paper in his hand.
///
/// The whole reason this file is more than four lines is <see cref="TaxMode"/>:
///
///   * <b>Exclusive</b> — the supplier's rates are net, the tax is added, the bill grows by it.
///   * <b>Inclusive</b> — the rates already contain the tax, the bill does not grow, and the tax
///     figure is worked backwards out of the taxable amount so it can still be reported.
///
/// Both arithmetics are enforced by <c>ck_purchase_total</c>, which branches on the mode, so a
/// mistake here fails at the database rather than saving a bill that does not add up.
/// </summary>
public static class PurchaseTotals
{
    public readonly record struct Input(
        int SubtotalPaisa,
        int DiscountPaisa,
        ChargeType TaxType,
        decimal? TaxRate,
        int TaxAmountPaisa,
        TaxMode? TaxMode,
        int OtherChargesPaisa);

    public readonly record struct Result(
        int SubtotalPaisa,
        int DiscountPaisa,
        int TaxPaisa,
        int OtherChargesPaisa,
        int TotalPaisa);

    public static Result Compute(Input input)
    {
        var subtotal = Math.Max(input.SubtotalPaisa, 0);

        // Bill-level, never per line, and never more than the bill — the check constraint says
        // so too, but clamping here means the Owner sees a sane number rather than an exception.
        var discount = Math.Clamp(input.DiscountPaisa, 0, subtotal);

        var taxable = subtotal - discount;
        var other = Math.Max(input.OtherChargesPaisa, 0);

        if (input.TaxType == ChargeType.None)
        {
            return new Result(subtotal, discount, 0, other, taxable + other);
        }

        var inclusive = input.TaxMode == Data.Enums.TaxMode.Inclusive;

        var tax = input.TaxType switch
        {
            // Backing tax out of a tax-inclusive amount: 118 at 18% holds 18, not 21.24.
            ChargeType.Percent when inclusive =>
                RoundHalfUp(taxable * (input.TaxRate ?? 0m) / (100m + (input.TaxRate ?? 0m))),

            ChargeType.Percent =>
                RoundHalfUp(taxable * (input.TaxRate ?? 0m) / 100m),

            // A flat figure said to be already inside the bill cannot exceed the bill.
            ChargeType.Amount when inclusive =>
                Math.Clamp(input.TaxAmountPaisa, 0, taxable),

            _ => Math.Max(input.TaxAmountPaisa, 0)
        };

        var total = inclusive
            ? taxable + other
            : taxable + tax + other;

        return new Result(subtotal, discount, tax, other, total);
    }

    /// <summary>
    /// Recomputes a purchase in place from its own fields.
    ///
    /// Also normalises the tax shape, because <c>ck_purchase_tax_shape</c> insists there is
    /// exactly one representation of "no tax": type none, no mode, no rate, zero amount. A form
    /// that leaves a stale rate behind when the Owner switches tax off would otherwise be
    /// rejected by the database with nothing useful to say.
    /// </summary>
    public static Result Apply(Purchase purchase, int subtotalPaisa)
    {
        var result = Compute(new Input(
            subtotalPaisa,
            purchase.DiscountPaisa,
            purchase.TaxType,
            purchase.TaxRate,
            purchase.TaxPaisa,
            purchase.TaxMode,
            purchase.OtherChargesPaisa));

        purchase.SubtotalPaisa = result.SubtotalPaisa;
        purchase.DiscountPaisa = result.DiscountPaisa;
        purchase.TaxPaisa = result.TaxPaisa;
        purchase.OtherChargesPaisa = result.OtherChargesPaisa;
        purchase.TotalPaisa = result.TotalPaisa;

        if (purchase.TaxType == ChargeType.None)
        {
            purchase.TaxMode = null;
            purchase.TaxRate = null;
        }
        else
        {
            purchase.TaxMode ??= Data.Enums.TaxMode.Exclusive;

            // Rate belongs to percent and nothing else.
            if (purchase.TaxType != ChargeType.Percent) purchase.TaxRate = null;
        }

        return result;
    }

    public static int Subtotal(IEnumerable<PurchaseLine> lines) =>
        lines.Sum(l => l.LineTotalPaisa);

    /// <summary>
    /// What one line costs, from a rate the Owner typed in purchase units.
    ///
    /// The total is what gets stored and what the supplier is owed; the per-base rate is derived
    /// from it afterwards, never the other way round. A rate times a decimal quantity does not
    /// reliably land on a whole paisa, and a bill that is a rupee out because of it is a bill
    /// the Owner cannot reconcile.
    /// </summary>
    public static int LineTotal(decimal quantityEntered, int ratePerPurchaseUnitPaisa) =>
        RoundHalfUp(quantityEntered * ratePerPurchaseUnitPaisa);

    /// <summary>Costing only. Never multiply this back out to rebuild a total.</summary>
    public static decimal UnitCostPerBase(int lineTotalPaisa, decimal quantityBase) =>
        quantityBase == 0 ? 0m : decimal.Round(lineTotalPaisa / quantityBase, 4);

    private static int RoundHalfUp(decimal value) =>
        (int)decimal.Round(value, 0, MidpointRounding.AwayFromZero);
}
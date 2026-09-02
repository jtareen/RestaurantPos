using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Components.Common;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>
/// How a bill stands, derived and never stored.
///
/// <see cref="Returned"/> is not exclusive with the others — a bill can be part paid and have a
/// return against it — so it is exposed separately on the row rather than folded in here.
/// </summary>
public enum PurchaseStatus
{
    Paid,
    PartlyPaid,
    Unpaid,
    Overdue,
    Voided
}

/// <summary>One line of the purchase register.</summary>
public sealed record PurchaseRow(
    int Id,
    string PurchaseNo,
    DateOnly PurchaseDate,
    DateOnly? DueDate,
    int SupplierId,
    string SupplierName,
    string? SupplierInvoiceNo,
    string LocationName,
    int LineCount,
    int TotalPaisa,
    int ReturnedPaisa,
    int SettledPaisa,
    bool IsVoided)
{
    public int OutstandingPaisa =>
        IsVoided ? 0 : Math.Max(TotalPaisa - ReturnedPaisa - SettledPaisa, 0);

    public bool HasReturn => ReturnedPaisa > 0;

    public PurchaseStatus Status(DateOnly today) =>
        IsVoided ? PurchaseStatus.Voided
        : OutstandingPaisa == 0 ? PurchaseStatus.Paid
        : DueDate is not null && DueDate < today ? PurchaseStatus.Overdue
        : SettledPaisa > 0 ? PurchaseStatus.PartlyPaid
        : PurchaseStatus.Unpaid;

    public int? DaysOverdue(DateOnly today) =>
        DueDate is null || DueDate >= today || OutstandingPaisa == 0
            ? null
            : today.DayNumber - DueDate.Value.DayNumber;

    public string TotalText => Money.Format(TotalPaisa);
    public string OutstandingText => Money.Format(OutstandingPaisa);
}

public sealed record PurchaseFilter(
    DateOnly? From = null,
    DateOnly? To = null,
    int? SupplierId = null,
    PurchaseStatus? Status = null,
    string? Search = null,
    bool IncludeVoided = true);

/// <summary>One item on a bill, as the detail screen shows it.</summary>
public sealed record PurchaseLineRow(
    int Id,
    int InventoryItemId,
    string ItemName,
    decimal QuantityBase,
    decimal? QuantityEntered,
    string? EnteredUnit,
    decimal UnitsPerPurchase,
    int LineTotalPaisa,
    decimal UnitCostPerBasePaisa,
    DateOnly? ExpiryDate,
    string? BatchCode,
    decimal ReturnedBase,
    string? Notes)
{
    public decimal RemainingBase => QuantityBase - ReturnedBase;

    /// <summary>"2 bori" — in whatever unit the delivery was actually counted in.</summary>
    public string QuantityText =>
        $"{QuantityEntered ?? QuantityBase:0.###} {EnteredUnit}".TrimEnd();

    /// <summary>Rate per entered unit, which is the number on the supplier's paper.</summary>
    public int RatePaisa => (int)decimal.Round(UnitCostPerBasePaisa * UnitsPerPurchase, 0);

    public string RateText => $"{Money.Format(RatePaisa)}/{EnteredUnit}";

    public string TotalText => Money.Format(LineTotalPaisa);
}

/// <summary>A return or a payment shown under a bill.</summary>
public sealed record LinkedDocumentRow(
    int Id, string DocumentNo, DateOnly Date, int AmountPaisa, bool IsVoided, string? Note)
{
    public string AmountText => Money.Format(AmountPaisa);
}

/// <summary>Everything the purchase detail screen renders.</summary>
public sealed record PurchaseDetailView(
    PurchaseRow Header,
    IReadOnlyList<PurchaseLineRow> Lines,
    IReadOnlyList<LinkedDocumentRow> Returns,
    IReadOnlyList<LinkedDocumentRow> Payments,
    string? Notes,
    string CreatedByName,
    DateTime CreatedAtUtc,
    string? VoidReason,
    string? VoidedByName,
    int SubtotalPaisa,
    int DiscountPaisa,
    ChargeType TaxType,
    decimal? TaxRate,
    TaxMode? TaxMode,
    int TaxPaisa,
    int OtherChargesPaisa)
{
    public bool HasTax => TaxType != ChargeType.None;

    /// <summary>
    /// "Tax (18%)" or "of which tax (18% included)". The inclusive wording matters: the figure
    /// is inside the total, and a line that just says "Tax" invites the Owner to add it again
    /// when checking against the supplier's paper.
    /// </summary>
    public string TaxLabel
    {
        get
        {
            if (!HasTax) return "";

            var rate = TaxType == ChargeType.Percent && TaxRate is not null
                ? $" ({TaxRate.Value:0.##}%)"
                : "";

            return TaxMode == RestaurantPos.Data.Enums.TaxMode.Inclusive
                        ? $"of which tax{rate}"
                        : $"Tax{rate}";
        }
    }

    /// <summary>"Total Rs 42,000 · Returned Rs 3,200 · Paid Rs 20,000 · Outstanding Rs 18,800"</summary>
    public string MoneySummary
    {
        get
        {
            var parts = new List<string> { $"Total {Header.TotalText}" };

            if (Header.ReturnedPaisa > 0) parts.Add($"Returned {Money.Format(Header.ReturnedPaisa)}");
            if (Header.SettledPaisa > 0) parts.Add($"Paid {Money.Format(Header.SettledPaisa)}");

            parts.Add($"Outstanding {Header.OutstandingText}");

            return string.Join(" · ", parts);
        }
    }
}

/// <summary>One supplier on the list, sorted by what is owed.</summary>
public sealed record SupplierRow(
    int Id,
    string Name,
    string? Phone,
    int? CreditDays,
    bool IsActive,
    int BalancePaisa,
    int OverduePaisa,
    DateOnly? LastPurchaseDate,
    DateOnly? LastPaymentDate)
{
    /// <summary>Positive means the restaurant owes them.</summary>
    public bool WeOwe => BalancePaisa > 0;

    public bool InAdvance => BalancePaisa < 0;

    public bool IsSettled => BalancePaisa == 0;

    /// <summary>
    /// Never a minus sign. "Rs 2,000 advance" says which way the money points without asking
    /// the Owner to work out a convention.
    /// </summary>
    public string BalanceText => BalancePaisa switch
    {
        > 0 => Money.Format(BalancePaisa),
        < 0 => $"{Money.Format(-BalancePaisa)} advance",
        _ => "—"
    };
}

/// <summary>One row of the khata, with the balance as it stood after that entry.</summary>
public sealed record StatementRow(
    int Id,
    DateOnly EntryDate,
    SupplierLedgerEntryType EntryType,
    int AmountPaisa,
    int RunningBalancePaisa,
    string? DocumentNo,
    string? Notes,
    bool IsReversal)
{
    /// <summary>Money going onto the account — a bill, or a refund received.</summary>
    public int? CreditPaisa => AmountPaisa > 0 ? AmountPaisa : null;

    /// <summary>Money coming off — a payment made, or goods sent back.</summary>
    public int? DebitPaisa => AmountPaisa < 0 ? -AmountPaisa : null;

    public string TypeLabel => EntryType switch
    {
        SupplierLedgerEntryType.Opening => "Opening",
        SupplierLedgerEntryType.Purchase => "Purchase",
        SupplierLedgerEntryType.PurchaseReturn => "Return",
        SupplierLedgerEntryType.Payment => AmountPaisa > 0 ? "Refund" : "Payment",
        _ => "Adjustment"
    };

    public string BalanceText => Money.Format(Math.Abs(RunningBalancePaisa))
                                 + (RunningBalancePaisa < 0 ? " adv" : "");
}

/// <summary>One line of the payment register.</summary>
public sealed record PaymentRow(
    int Id,
    string PaymentNo,
    DateOnly PaymentDate,
    int SupplierId,
    string SupplierName,
    PaymentDirection Direction,
    int AmountPaisa,
    PaymentMethod Method,
    string? Reference,
    int AllocatedPaisa,
    bool IsVoided)
{
    public int OnAccountPaisa => Math.Max(AmountPaisa - AllocatedPaisa, 0);

    public bool IsRefund => Direction == PaymentDirection.Received;

    public string AmountText => Money.Format(AmountPaisa);

    public string MethodLabel => Method switch
    {
        PaymentMethod.Cash => "Cash",
        PaymentMethod.BankTransfer => "Bank transfer",
        PaymentMethod.Cheque => "Cheque",
        PaymentMethod.Card => "Card",
        _ => "Other"
    };
}

public sealed record PaymentFilter(
    DateOnly? From = null,
    DateOnly? To = null,
    int? SupplierId = null,
    PaymentDirection? Direction = null,
    PaymentMethod? Method = null,
    bool IncludeVoided = true);

/// <summary>One line of the returns register.</summary>
public sealed record ReturnRow(
    int Id,
    string ReturnNo,
    DateOnly ReturnDate,
    int PurchaseId,
    string PurchaseNo,
    int SupplierId,
    string SupplierName,
    int TotalPaisa,
    string? Reason,
    bool IsVoided)
{
    public string TotalText => Money.Format(TotalPaisa);
}

/// <summary>One supplier's debt, split by how late it is.</summary>
public sealed record AgingRow(
    int SupplierId,
    string SupplierName,
    int CurrentPaisa,
    int Days1To15Paisa,
    int Days16To30Paisa,
    int Over30Paisa)
{
    public int TotalPaisa => CurrentPaisa + Days1To15Paisa + Days16To30Paisa + Over30Paisa;

    public int OverduePaisa => Days1To15Paisa + Days16To30Paisa + Over30Paisa;
}

/// <summary>The purchasing half of the inventory overview.</summary>
public sealed record PurchasingSummary(
    int PayablePaisa,
    int OverduePaisa,
    int OverdueBillCount,
    int SupplierCount,
    int BoughtThisMonthPaisa,
    int PurchaseCountThisMonth,
    int PaidThisMonthPaisa)
{
    public string PayableText => Money.Format(PayablePaisa);
    public string BoughtText => Money.Format(BoughtThisMonthPaisa);
    public string PaidText => Money.Format(PaidThisMonthPaisa);

    /// <summary>
    /// Accrual minus cash, which is not a balance — it is the gap between what was bought this
    /// month and what was handed over this month, and the card should say so.
    /// </summary>
    public int GapPaisa => BoughtThisMonthPaisa - PaidThisMonthPaisa;
}
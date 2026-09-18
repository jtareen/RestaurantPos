using RestaurantPos.Web.Components.Common;

namespace RestaurantPos.Web.Services.Reports;

/// <summary>One line of the sales-by-waiter section.</summary>
public sealed record WaiterSales(string Name, int OrderCount, int AmountPaisa)
{
    public string AmountText => Money.Format(AmountPaisa);
}

/// <summary>One line of the sales-by-item section. Quantity is what was charged for.</summary>
public sealed record ItemSales(string Name, int Quantity, int AmountPaisa)
{
    public string AmountText => Money.Format(AmountPaisa);
}

/// <summary>Expenses for the day, grouped by category and split by whether the cash left.</summary>
public sealed record ExpenseLine(string Category, int PaidPaisa, int UnpaidPaisa)
{
    public int TotalPaisa => PaidPaisa + UnpaidPaisa;
}

/// <summary>Money handed to one supplier on the day, net of any refund received back.</summary>
public sealed record SupplierPaymentLine(string Supplier, int AmountPaisa)
{
    public string AmountText => Money.Format(AmountPaisa);
}

/// <summary>A bill received on the day. Listed apart from cash, because credit is not spending.</summary>
public sealed record PurchaseLineSummary(string Supplier, string PurchaseNo, int TotalPaisa);

/// <summary>
/// One business day, closed off.
///
/// <b>One session, one clock.</b> Sales come from <c>business_day_id</c>, because an order
/// belongs to the session it was taken in. Expenses, payments and purchases carry no day link
/// and their own dates are backdatable, so they are matched on when they were <em>entered</em> —
/// between the day opening and its close, or now while it is open. Everything on the report is
/// therefore what happened during this shift, and a session running past midnight stays whole.
/// </summary>
public sealed record DailyReport
{
    // -- identity, for the printed header --
    public required string RestaurantName { get; init; }
    public string? Address { get; init; }
    public string? Phone { get; init; }
    public byte[]? Logo { get; init; }

    // -- the day --
    public required int BusinessDayId { get; init; }
    public required DateOnly BusinessDate { get; init; }
    public required DateTime OpenedAtLocal { get; init; }
    public DateTime? ClosedAtLocal { get; init; }
    public required bool IsOpen { get; init; }
    public string? OpenedBy { get; init; }
    public string? ClosedBy { get; init; }
    public required DateTime PrintedAtLocal { get; init; }

    // -- sales --
    public required int OrderCount { get; init; }
    public required int CancelledCount { get; init; }
    public required int VoidedCount { get; init; }
    public required int VoidedPaisa { get; init; }

    public required int SubtotalPaisa { get; init; }
    public required int DiscountPaisa { get; init; }
    public required int ServiceChargePaisa { get; init; }
    public required int TaxPaisa { get; init; }
    public required int RoundingPaisa { get; init; }
    public required int NetPaisa { get; init; }

    public required int DineInCount { get; init; }
    public required int DineInPaisa { get; init; }
    public required int TakeAwayCount { get; init; }
    public required int TakeAwayPaisa { get; init; }

    public required IReadOnlyList<WaiterSales> Waiters { get; init; }
    public required IReadOnlyList<ItemSales> Items { get; init; }

    /// <summary>
    /// What the food sold today cost, from the cost stamped on each sale movement.
    ///
    /// Zero means no sale carried a cost — either nothing sold, or the sales predate cost
    /// stamping. The report says "not recorded" rather than printing a 100% margin it cannot
    /// stand behind.
    /// </summary>
    public required int FoodCostPaisa { get; init; }

    // -- money out, matched on the calendar date --
    public required IReadOnlyList<ExpenseLine> Expenses { get; init; }
    public required IReadOnlyList<SupplierPaymentLine> SupplierPayments { get; init; }
    public required IReadOnlyList<PurchaseLineSummary> Purchases { get; init; }

    // ---- derived ----

    public int ExpensesPaidPaisa => Expenses.Sum(e => e.PaidPaisa);
    public int ExpensesUnpaidPaisa => Expenses.Sum(e => e.UnpaidPaisa);
    public int SupplierPaidPaisa => SupplierPayments.Sum(p => p.AmountPaisa);
    public int PurchasesPaisa => Purchases.Sum(p => p.TotalPaisa);

    /// <summary>Cash that actually left today: expenses marked paid, plus supplier payments.</summary>
    public int CashOutPaisa => ExpensesPaidPaisa + SupplierPaidPaisa;

    /// <summary>
    /// Sales less cash out.
    ///
    /// Deliberately <em>not</em> called a cash reconciliation. An order carries no payment
    /// method, so every sale counts as money in — if a customer paid by card or transfer the
    /// drawer will legitimately be short by that amount and this report cannot tell you which.
    /// Add a payment method to the order and this becomes a real till figure.
    /// </summary>
    public int ExpectedInDrawerPaisa => NetPaisa - CashOutPaisa;

    public int ItemsSoldCount => Items.Sum(i => i.Quantity);

    public int AverageOrderPaisa => OrderCount == 0 ? 0 : NetPaisa / OrderCount;

    public bool HasFoodCost => FoodCostPaisa > 0;

    /// <summary>Gross margin on the food, when the cost is known.</summary>
    public int? MarginPercent =>
        !HasFoodCost || NetPaisa <= 0
            ? null
            : (int)Math.Round((NetPaisa - FoodCostPaisa) * 100m / NetPaisa);

    public bool HasMoneyOut =>
        Expenses.Count > 0 || SupplierPayments.Count > 0 || Purchases.Count > 0;

    public string NetText => Money.Format(NetPaisa);
    public string CashOutText => Money.Format(CashOutPaisa);
    public string DrawerText => Money.Format(ExpectedInDrawerPaisa);
    public string FoodCostText => Money.Format(FoodCostPaisa);
}

/// <summary>One choosable day in the report's day picker.</summary>
public sealed record BusinessDayOption(
    int Id, DateOnly BusinessDate, DateTime OpenedAtUtc, bool IsOpen, int NetPaisa)
{
    public string Label =>
        $"{BusinessDate:ddd, dd MMM yyyy}{(IsOpen ? " · open" : "")}";
}
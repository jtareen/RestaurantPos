using RestaurantPos.Data.Enums;

namespace RestaurantPos.Data.Entities;

/// <summary>
/// Owner-managed expense classification. Deliberately standalone - no connection to
/// menu, suppliers or inventory.
/// </summary>
public class ExpenseCategory
{
    public int Id { get; set; }

    /// <summary>English only. These never print on a customer receipt.</summary>
    public string Name { get; set; } = "";

    /// <summary>Hides from the picker without deleting. Needed once expenses reference it.</summary>
    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public ICollection<Expense> Expenses { get; set; } = new List<Expense>();
}

/// <summary>
/// General bookkeeping. Fully standalone: nothing in the order, menu or table flow reads
/// or writes this. No business day link - expenses are backdated freely and never gate
/// the day rollover. Hard-deletable, no void flag.
/// </summary>
public class Expense
{
    public int Id { get; set; }

    public int ExpenseCategoryId { get; set; }

    /// <summary>
    /// When the expense happened. Backdatable. Every report groups by this, never by PaidAtUtc.
    /// A date, not a timestamp - nobody needs the minute the vegetables were bought.
    /// </summary>
    public DateOnly ExpenseDate { get; set; }

    public int AmountPaisa { get; set; }

    public ExpensePaymentStatus PaymentStatus { get; set; } = ExpensePaymentStatus.Paid;

    /// <summary>Set when marked paid, null while unpaid. Answers "how much cash actually went out".</summary>
    public DateTime? PaidAtUtc { get; set; }

    /// <summary>Free text by design. There is no supplier table in Phase 1.</summary>
    public string? VendorName { get; set; }

    public string? Notes { get; set; }

    public string CreatedByUserId { get; set; } = "";

    /// <summary>Audit only. Differs from ExpenseDate on backdated entries.</summary>
    public DateTime CreatedAtUtc { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public ExpenseCategory ExpenseCategory { get; set; } = null!;
}
using System.ComponentModel.DataAnnotations;
using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Expenses;

// ---- read models ----

public class ExpenseListItem
{
    public int Id { get; set; }
    public int ExpenseCategoryId { get; set; }
    public string CategoryName { get; set; } = "";
    public DateOnly ExpenseDate { get; set; }
    public int AmountPaisa { get; set; }
    public ExpensePaymentStatus PaymentStatus { get; set; }
    public DateTime? PaidAtUtc { get; set; }
    public string? VendorName { get; set; }
    public string? Notes { get; set; }
}

public class ExpenseCategoryListItem
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool IsActive { get; set; }
    public int SortOrder { get; set; }

    /// <summary>How many expenses reference this category. Drives whether a hard delete is safe.</summary>
    public int ExpenseCount { get; set; }
}

// ---- filter ----

public class ExpenseFilter
{
    /// <summary>Matches against vendor name and notes.</summary>
    public string? Search { get; set; }
    public int? CategoryId { get; set; }
    public ExpensePaymentStatus? PaymentStatus { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
}

// ---- write models (bound directly by the create/edit forms) ----

public class CreateExpenseModel
{
    [Required(ErrorMessage = "Choose a category.")]
    public int? ExpenseCategoryId { get; set; }

    [Required]
    public DateOnly ExpenseDate { get; set; } = DateOnly.FromDateTime(DateTime.Today);

    /// <summary>Rupees, as typed by the Owner. Converted to paisa at the service boundary.</summary>
    [Range(0.01, 999_999_999, ErrorMessage = "Enter an amount greater than zero.")]
    public decimal AmountRupees { get; set; }

    public ExpensePaymentStatus PaymentStatus { get; set; } = ExpensePaymentStatus.Paid;

    [StringLength(120, ErrorMessage = "Vendor name is too long.")]
    public string? VendorName { get; set; }

    [StringLength(500, ErrorMessage = "Notes are too long.")]
    public string? Notes { get; set; }
}

public class EditExpenseModel
{
    public int Id { get; set; }

    [Required(ErrorMessage = "Choose a category.")]
    public int? ExpenseCategoryId { get; set; }

    [Required]
    public DateOnly ExpenseDate { get; set; }

    [Range(0.01, 999_999_999, ErrorMessage = "Enter an amount greater than zero.")]
    public decimal AmountRupees { get; set; }

    public ExpensePaymentStatus PaymentStatus { get; set; }

    [StringLength(120, ErrorMessage = "Vendor name is too long.")]
    public string? VendorName { get; set; }

    [StringLength(500, ErrorMessage = "Notes are too long.")]
    public string? Notes { get; set; }
}

// ---- result type ----
// Self-contained rather than reused from Services/Common/OperationResult.cs, since that
// type's exact shape wasn't available for reference here. Swap this out for the shared
// type if its shape matches — Succeeded + a flat error list is the common denominator.

public class SaveResult
{
    public bool Succeeded { get; private init; }
    public string? FieldName { get; private init; }
    public string? ErrorMessage { get; private init; }

    public static SaveResult Success() => new() { Succeeded = true };

    public static SaveResult Fail(string errorMessage, string? fieldName = null) =>
        new() { Succeeded = false, ErrorMessage = errorMessage, FieldName = fieldName };
}

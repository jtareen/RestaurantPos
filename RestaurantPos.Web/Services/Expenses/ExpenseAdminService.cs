using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Expenses;

/// <summary>
/// Owner-only writes for expenses and expense categories.
///
/// Lifecycle rules this enforces (see lifecycle-rules.md, Part 4):
///  - An expense is fully editable for its entire life; nothing ever freezes it.
///  - An expense is hard-deleted, no void flag, confirmation dialog is the only gate.
///  - A category can only be picked for a *new* expense while IsActive.
///  - A category can only be hard-deleted while no expense references it; otherwise
///    the caller should offer deactivation instead. The check happens here, before
///    the FK ever gets a chance to throw, so the Owner sees a real count.
///  - Renaming a category is unrestricted but rewrites history (expenses don't
///    snapshot the category name) — the confirmation copy for that lives in the UI.
///
/// Each method opens its own context from the factory. A circuit-scoped AppDbContext shared
/// with ExpenseQueryService meant a write kicked off from a row button could overlap the
/// table reload that was still draining, which is what produced "A second operation was
/// started on this context instance". Load-mutate-save still happens inside one method, so
/// change tracking works exactly as before.
/// </summary>
public class ExpenseAdminService(IDbContextFactory<AppDbContext> factory, TimeProvider clock)
{
    // ---- expense ----

    public async Task<SaveResult> CreateExpenseAsync(CreateExpenseModel model, string createdByUserId, CancellationToken ct)
    {
        if (model.ExpenseCategoryId is not int categoryId)
        {
            return SaveResult.Fail("Choose a category.", nameof(CreateExpenseModel.ExpenseCategoryId));
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var categoryIsActive = await db.ExpenseCategories
            .Where(c => c.Id == categoryId)
            .Select(c => (bool?)c.IsActive)
            .FirstOrDefaultAsync(ct);

        if (categoryIsActive is not true)
        {
            return SaveResult.Fail("That category isn't available anymore.", nameof(CreateExpenseModel.ExpenseCategoryId));
        }

        var amountPaisa = ToPaisa(model.AmountRupees);
        if (amountPaisa <= 0)
        {
            return SaveResult.Fail("Enter an amount greater than zero.", nameof(CreateExpenseModel.AmountRupees));
        }

        var now = clock.GetUtcNow().UtcDateTime;

        var expense = new Expense
        {
            ExpenseCategoryId = categoryId,
            ExpenseDate = model.ExpenseDate,
            AmountPaisa = amountPaisa,
            PaymentStatus = model.PaymentStatus,
            PaidAtUtc = model.PaymentStatus == ExpensePaymentStatus.Paid ? now : null,
            VendorName = NullIfBlank(model.VendorName),
            Notes = NullIfBlank(model.Notes),
            CreatedByUserId = createdByUserId,
            CreatedAtUtc = now
        };

        db.Expenses.Add(expense);
        await db.SaveChangesAsync(ct);

        return SaveResult.Success();
    }

    public async Task<SaveResult> UpdateExpenseAsync(EditExpenseModel model, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var expense = await db.Expenses.FirstOrDefaultAsync(e => e.Id == model.Id, ct);
        if (expense is null)
        {
            return SaveResult.Fail("That expense no longer exists.");
        }

        if (model.ExpenseCategoryId is not int categoryId)
        {
            return SaveResult.Fail("Choose a category.", nameof(EditExpenseModel.ExpenseCategoryId));
        }

        // Reclassifying onto an inactive category is blocked for *new* choices, but the
        // category already on this row is always a legal keep-as-is — only check when
        // it's actually changing.
        if (categoryId != expense.ExpenseCategoryId)
        {
            var categoryIsActive = await db.ExpenseCategories
                .Where(c => c.Id == categoryId)
                .Select(c => (bool?)c.IsActive)
                .FirstOrDefaultAsync(ct);

            if (categoryIsActive is not true)
            {
                return SaveResult.Fail("That category isn't available anymore.", nameof(EditExpenseModel.ExpenseCategoryId));
            }
        }

        var amountPaisa = ToPaisa(model.AmountRupees);
        if (amountPaisa <= 0)
        {
            return SaveResult.Fail("Enter an amount greater than zero.", nameof(EditExpenseModel.AmountRupees));
        }

        var now = clock.GetUtcNow().UtcDateTime;

        expense.ExpenseCategoryId = categoryId;
        expense.ExpenseDate = model.ExpenseDate;
        expense.AmountPaisa = amountPaisa;
        expense.VendorName = NullIfBlank(model.VendorName);
        expense.Notes = NullIfBlank(model.Notes);

        // Marking paid stamps PaidAtUtc; reverting to unpaid clears it — keeps the
        // ck_expense_paid_shape constraint satisfied from the app side too.
        if (model.PaymentStatus != expense.PaymentStatus)
        {
            expense.PaymentStatus = model.PaymentStatus;
            expense.PaidAtUtc = model.PaymentStatus == ExpensePaymentStatus.Paid ? now : null;
        }

        expense.UpdatedAtUtc = now;

        await db.SaveChangesAsync(ct);
        return SaveResult.Success();
    }

    /// <summary>Quick toggle from the table row, without opening the edit dialog.</summary>
    public async Task<SaveResult> SetPaymentStatusAsync(int expenseId, ExpensePaymentStatus status, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var expense = await db.Expenses.FirstOrDefaultAsync(e => e.Id == expenseId, ct);
        if (expense is null)
        {
            return SaveResult.Fail("That expense no longer exists.");
        }

        var now = clock.GetUtcNow().UtcDateTime;

        expense.PaymentStatus = status;
        expense.PaidAtUtc = status == ExpensePaymentStatus.Paid ? now : null;
        expense.UpdatedAtUtc = now;

        await db.SaveChangesAsync(ct);
        return SaveResult.Success();
    }

    /// <summary>Hard delete. No void flag, no gates beyond the confirmation dialog upstream.</summary>
    public async Task<SaveResult> DeleteExpenseAsync(int expenseId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var expense = await db.Expenses.FirstOrDefaultAsync(e => e.Id == expenseId, ct);
        if (expense is null)
        {
            return SaveResult.Success(); // already gone — deleting again is a no-op, not an error
        }

        db.Expenses.Remove(expense);
        await db.SaveChangesAsync(ct);
        return SaveResult.Success();
    }

    // ---- expense category ----

    public async Task<SaveResult> CreateCategoryAsync(string name, int sortOrder, CancellationToken ct)
    {
        name = name.Trim();

        if (string.IsNullOrWhiteSpace(name))
        {
            return SaveResult.Fail("Enter a name.", "Name");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var exists = await db.ExpenseCategories.AnyAsync(c => c.Name == name, ct);
        if (exists)
        {
            return SaveResult.Fail("A category with that name already exists.", "Name");
        }

        db.ExpenseCategories.Add(new ExpenseCategory
        {
            Name = name,
            SortOrder = sortOrder,
            IsActive = true,
            CreatedAtUtc = clock.GetUtcNow().UtcDateTime
        });

        await db.SaveChangesAsync(ct);
        return SaveResult.Success();
    }

    /// <summary>
    /// Renaming rewrites history by design — categories aren't snapshotted onto
    /// expenses. The caller is responsible for showing the "this relabels N past
    /// expenses" warning before calling this.
    /// </summary>
    public async Task<SaveResult> UpdateCategoryAsync(int id, string name, int sortOrder, CancellationToken ct)
    {
        name = name.Trim();

        if (string.IsNullOrWhiteSpace(name))
        {
            return SaveResult.Fail("Enter a name.", "Name");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.ExpenseCategories.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null)
        {
            return SaveResult.Fail("That category no longer exists.");
        }

        var duplicate = await db.ExpenseCategories.AnyAsync(c => c.Id != id && c.Name == name, ct);
        if (duplicate)
        {
            return SaveResult.Fail("A category with that name already exists.", "Name");
        }

        category.Name = name;
        category.SortOrder = sortOrder;
        category.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;

        await db.SaveChangesAsync(ct);
        return SaveResult.Success();
    }

    public async Task<SaveResult> SetCategoryActiveAsync(int id, bool active, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.ExpenseCategories.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null)
        {
            return SaveResult.Fail("That category no longer exists.");
        }

        category.IsActive = active;
        category.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;

        await db.SaveChangesAsync(ct);
        return SaveResult.Success();
    }

    /// <summary>
    /// Hard delete, allowed only while unused. Checked here explicitly rather than
    /// letting the FK Restrict throw, so the Owner sees "used by 47 expenses" instead
    /// of a database error.
    /// </summary>
    public async Task<SaveResult> DeleteCategoryAsync(int id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.ExpenseCategories.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null)
        {
            return SaveResult.Success();
        }

        var usageCount = await db.Expenses.CountAsync(e => e.ExpenseCategoryId == id, ct);
        if (usageCount > 0)
        {
            return SaveResult.Fail(
                $"This category is used by {usageCount} expense{(usageCount == 1 ? "" : "s")}. " +
                "Deactivate it instead, or delete those expenses first.");
        }

        db.ExpenseCategories.Remove(category);
        await db.SaveChangesAsync(ct);
        return SaveResult.Success();
    }

    // ---- helpers ----

    private static int ToPaisa(decimal rupees) => (int)Math.Round(rupees * 100m, MidpointRounding.AwayFromZero);

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
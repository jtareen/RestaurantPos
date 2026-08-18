using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Expenses;

/// <summary>
/// Read-only. Expenses are fully standalone (see schema notes) — nothing here touches
/// orders, menu, or table state.
/// </summary>
public class ExpenseQueryService(AppDbContext db)
{
    private static readonly HashSet<string> SortableColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "date", "category", "amount", "status", "vendor"
    };

    public async Task<PagedResult<ExpenseListItem>> SearchExpensesAsync(
        ExpenseFilter filter,
        int page,
        int pageSize,
        string? sortLabel,
        bool descending,
        CancellationToken ct)
    {
        var query = db.Expenses.AsNoTracking()
            .Include(e => e.ExpenseCategory)
            .AsQueryable();

        if (filter.CategoryId is int categoryId)
        {
            query = query.Where(e => e.ExpenseCategoryId == categoryId);
        }

        if (filter.PaymentStatus is { } status)
        {
            query = query.Where(e => e.PaymentStatus == status);
        }

        if (filter.From is { } from)
        {
            query = query.Where(e => e.ExpenseDate >= from);
        }

        if (filter.To is { } to)
        {
            query = query.Where(e => e.ExpenseDate <= to);
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var term = filter.Search.Trim();
            query = query.Where(e =>
                (e.VendorName != null && EF.Functions.ILike(e.VendorName, $"%{term}%")) ||
                (e.Notes != null && EF.Functions.ILike(e.Notes, $"%{term}%")) ||
                EF.Functions.ILike(e.ExpenseCategory.Name, $"%{term}%"));
        }

        var total = await query.CountAsync(ct);

        var label = SortableColumns.Contains(sortLabel ?? "") ? sortLabel!.ToLowerInvariant() : "date";

        query = (label, descending) switch
        {
            ("category", false) => query.OrderBy(e => e.ExpenseCategory.Name).ThenByDescending(e => e.ExpenseDate),
            ("category", true) => query.OrderByDescending(e => e.ExpenseCategory.Name).ThenByDescending(e => e.ExpenseDate),
            ("amount", false) => query.OrderBy(e => e.AmountPaisa),
            ("amount", true) => query.OrderByDescending(e => e.AmountPaisa),
            ("status", false) => query.OrderBy(e => e.PaymentStatus).ThenByDescending(e => e.ExpenseDate),
            ("status", true) => query.OrderByDescending(e => e.PaymentStatus).ThenByDescending(e => e.ExpenseDate),
            ("vendor", false) => query.OrderBy(e => e.VendorName),
            ("vendor", true) => query.OrderByDescending(e => e.VendorName),
            (_, false) => query.OrderBy(e => e.ExpenseDate).ThenBy(e => e.Id),
            (_, true) => query.OrderByDescending(e => e.ExpenseDate).ThenByDescending(e => e.Id),
        };

        var items = await query
            .Skip(page * pageSize)
            .Take(pageSize)
            .Select(e => new ExpenseListItem
            {
                Id = e.Id,
                ExpenseCategoryId = e.ExpenseCategoryId,
                CategoryName = e.ExpenseCategory.Name,
                ExpenseDate = e.ExpenseDate,
                AmountPaisa = e.AmountPaisa,
                PaymentStatus = e.PaymentStatus,
                PaidAtUtc = e.PaidAtUtc,
                VendorName = e.VendorName,
                Notes = e.Notes
            })
            .ToListAsync(ct);

        // PagedResult<T> takes Items/Total via its constructor (no parameterless ctor),
        // so it's constructed positionally rather than with an object initializer.
        return new PagedResult<ExpenseListItem>(items, total);
    }

    /// <summary>For the entry-form picker — active categories only.</summary>
    public Task<List<ExpenseCategoryListItem>> GetActiveCategoriesAsync(CancellationToken ct) =>
        db.ExpenseCategories.AsNoTracking()
            .Where(c => c.IsActive)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .Select(c => new ExpenseCategoryListItem
            {
                Id = c.Id,
                Name = c.Name,
                IsActive = c.IsActive,
                SortOrder = c.SortOrder,
                ExpenseCount = c.Expenses.Count
            })
            .ToListAsync(ct);

    /// <summary>For the category admin dialog — every category, active or not, with usage counts.</summary>
    public Task<List<ExpenseCategoryListItem>> GetAllCategoriesAsync(CancellationToken ct) =>
        db.ExpenseCategories.AsNoTracking()
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .Select(c => new ExpenseCategoryListItem
            {
                Id = c.Id,
                Name = c.Name,
                IsActive = c.IsActive,
                SortOrder = c.SortOrder,
                ExpenseCount = c.Expenses.Count
            })
            .ToListAsync(ct);
}
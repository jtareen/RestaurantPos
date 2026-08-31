using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Expenses;

/// <summary>
/// Read-only. Expenses are fully standalone (see schema notes) — nothing here touches
/// orders, menu, or table state.
///
/// Every method opens its own short-lived context from the factory rather than sharing an
/// injected one. Under InteractiveServer the DI scope lasts for the whole circuit, so a
/// single AppDbContext would be shared by this service, ExpenseAdminService, and the
/// categories dialog at once — and DbContext is neither thread-safe nor reentrant. The
/// table's first ServerData load overlapping the page's category load was enough to throw
/// "A second operation was started on this context instance".
/// </summary>
public class ExpenseQueryService(IDbContextFactory<AppDbContext> factory)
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
        await using var db = await factory.CreateDbContextAsync(ct);

        // No Include: the Select below projects into ExpenseListItem, so EF generates the
        // join to expense_category on its own. An Include here would only add columns that
        // get thrown away.
        var query = db.Expenses.AsNoTracking().AsQueryable();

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

    /// <summary>
    /// For the entry-form picker — active categories only.
    ///
    /// Written as a full async method, not an expression body. With `await using` the context
    /// has to outlive the enumeration, and returning the Task unawaited would dispose it
    /// before ToListAsync ever ran.
    /// </summary>
    public async Task<List<ExpenseCategoryListItem>> GetActiveCategoriesAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.ExpenseCategories.AsNoTracking()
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
    }

    /// <summary>For the category admin dialog — every category, active or not, with usage counts.</summary>
    public async Task<List<ExpenseCategoryListItem>> GetAllCategoriesAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.ExpenseCategories.AsNoTracking()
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
}
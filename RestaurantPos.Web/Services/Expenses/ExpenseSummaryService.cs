using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Expenses;

/// <summary>
/// The figures behind the cards at the top of the expenses page.
///
/// Paid and unpaid are kept apart rather than folded into one total, for the same reason gross
/// and voided are separate on the sales side: "we spent 84,000 this month" reads very
/// differently once you know 31,000 of it has not actually left the till yet.
/// </summary>
public sealed record ExpenseSummary(
    int Count,
    int TotalPaisa,
    int PaidCount,
    int PaidPaisa,
    int UnpaidCount,
    int UnpaidPaisa,
    DateOnly? OldestUnpaid,
    string? TopCategoryName,
    int TopCategoryPaisa)
{
    public static ExpenseSummary Empty { get; } = new(0, 0, 0, 0, 0, 0, null, null, 0);

    /// <summary>Null when nothing is outstanding. Days, because weeks read as vague.</summary>
    public int? OldestUnpaidDays =>
        OldestUnpaid is { } d
            ? Math.Max((DateOnly.FromDateTime(DateTime.Today).DayNumber - d.DayNumber), 0)
            : null;
}

public sealed class ExpenseSummaryService(IDbContextFactory<AppDbContext> factory)
{
    /// <summary>
    /// Summarises exactly what the table is showing.
    ///
    /// The filtering below has to stay in step with <c>ExpenseQueryService.SearchExpensesAsync</c>.
    /// Cards that disagree with the rows under them are worse than no cards, so if the search
    /// predicate there ever changes, change it here in the same commit.
    /// </summary>
    public async Task<ExpenseSummary> SummariseAsync(
        ExpenseFilter filter, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query =
            from e in db.Set<Expense>().AsNoTracking()
            join c in db.Set<ExpenseCategory>().AsNoTracking() on e.ExpenseCategoryId equals c.Id
            select new { Expense = e, Category = c };

        if (filter.CategoryId is not null)
        {
            query = query.Where(x => x.Expense.ExpenseCategoryId == filter.CategoryId);
        }

        if (filter.PaymentStatus is not null)
        {
            query = query.Where(x => x.Expense.PaymentStatus == filter.PaymentStatus);
        }

        if (filter.From is not null)
        {
            query = query.Where(x => x.Expense.ExpenseDate >= filter.From);
        }

        if (filter.To is not null)
        {
            query = query.Where(x => x.Expense.ExpenseDate <= filter.To);
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var pattern = $"%{filter.Search.Trim()}%";

            query = query.Where(x =>
                (x.Expense.VendorName != null && EF.Functions.ILike(x.Expense.VendorName, pattern))
                || (x.Expense.Notes != null && EF.Functions.ILike(x.Expense.Notes, pattern))
                || EF.Functions.ILike(x.Category.Name, pattern));
        }

        // One round trip for the totals. The rows themselves are already paged by the table, so
        // this cannot lean on them — a card describing page one is not a card.
        var totals = await query
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                Total = g.Sum(x => x.Expense.AmountPaisa),
                PaidCount = g.Count(x => x.Expense.PaymentStatus == ExpensePaymentStatus.Paid),
                Paid = g.Sum(x => x.Expense.PaymentStatus == ExpensePaymentStatus.Paid
                    ? x.Expense.AmountPaisa
                    : 0),
                UnpaidCount = g.Count(x => x.Expense.PaymentStatus == ExpensePaymentStatus.Unpaid),
                Unpaid = g.Sum(x => x.Expense.PaymentStatus == ExpensePaymentStatus.Unpaid
                    ? x.Expense.AmountPaisa
                    : 0),

                // The oldest thing still owed. An unpaid bill from March is a different problem
                // from one entered yesterday, and nothing else on the page says which it is.
                OldestUnpaid = g
                    .Where(x => x.Expense.PaymentStatus == ExpensePaymentStatus.Unpaid)
                    .Min(x => (DateOnly?)x.Expense.ExpenseDate)
            })
            .FirstOrDefaultAsync(ct);

        if (totals is null) return ExpenseSummary.Empty;

        var top = await query
            .GroupBy(x => x.Category.Name)
            .Select(g => new { Name = g.Key, Total = g.Sum(x => x.Expense.AmountPaisa) })
            .OrderByDescending(g => g.Total)
            .FirstOrDefaultAsync(ct);

        return new ExpenseSummary(
            totals.Count,
            totals.Total,
            totals.PaidCount,
            totals.Paid,
            totals.UnpaidCount,
            totals.Unpaid,
            totals.OldestUnpaid,
            top?.Name,
            top?.Total ?? 0);
    }
}
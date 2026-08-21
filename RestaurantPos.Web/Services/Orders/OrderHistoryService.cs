using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Components.Common;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>Filters on the history table. All optional.</summary>
public sealed record OrderHistoryFilter(
    int? BusinessDayId = null,
    DateOnly? From = null,
    DateOnly? To = null,
    OrderType? OrderType = null,
    string? TakenByUserId = null,
    string? Search = null,
    bool IncludeVoided = true,
    int Page = 1,
    int PageSize = 50,
    int? AreaId = null,
    bool VoidedOnly = false);

/// <summary>One entry in a filter dropdown.</summary>
public sealed record FilterOption(string Id, string Label, string? Detail = null);

public sealed record HistoryRow(
    int Id,
    int OrderNum,
    DateOnly BusinessDate,
    OrderType OrderType,
    string PlacementLabel,
    string TakenByName,
    int LineCount,
    int SubtotalPaisa,
    int DiscountPaisa,
    int TotalPaisa,
    DateTime? CompletedAtUtc,
    bool IsVoided,
    string? VoidReason)
{
    public string TotalText => Money.Format(TotalPaisa);
}

/// <summary>
/// The four cards at the top of the history page.
///
/// Gross, voided and net are shown separately on purpose. Collapsed into one figure, the owner
/// cannot tell a slow day from a day with three reversals — and those need very different
/// responses.
/// </summary>
public sealed record SalesSummary(
    int OrderCount,
    int GrossPaisa,
    int VoidedCount,
    int VoidedPaisa,
    int DiscountPaisa)
{
    public int NetPaisa => GrossPaisa - VoidedPaisa;

    public int AverageOrderPaisa =>
        OrderCount - VoidedCount <= 0 ? 0 : NetPaisa / (OrderCount - VoidedCount);
}

public sealed class OrderHistoryService(IDbContextFactory<AppDbContext> factory)
{
    public async Task<PagedResult<HistoryRow>> ListAsync(
        OrderHistoryFilter filter, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = Filtered(db, filter);

        var total = await query.CountAsync(ct);

        var page = Math.Max(filter.Page, 1);
        var size = Math.Clamp(filter.PageSize, 10, 200);

        var rows = await query
            .OrderByDescending(o => o.CompletedAtUtc)
            .Skip((page - 1) * size)
            .Take(size)
            .Select(o => new
            {
                o.Id,
                o.OrderNum,
                o.BusinessDay.BusinessDate,
                o.OrderType,
                Placement = o.OrderType == OrderType.TakeAway
                    ? "Take-away"
                    : o.DiningTable != null
                        ? o.DiningTable.Area.Prefix + o.DiningTable.Name
                        : o.Area!.Name,
                o.TakenByUserId,
                LineCount = o.Items.Count(l => !l.IsVoided && l.LineType != LineType.DealComponent),
                o.SubtotalPaisa,
                o.DiscountPaisa,
                o.TotalPaisa,
                o.CompletedAtUtc,
                o.IsVoided,
                o.VoidReason
            })
            .ToListAsync(ct);

        var names = await ResolveNamesAsync(db, rows.Select(r => r.TakenByUserId), ct);

        var items = rows
            .Select(r => new HistoryRow(
                r.Id, r.OrderNum, r.BusinessDate, r.OrderType, r.Placement,
                names.GetValueOrDefault(r.TakenByUserId, ""),
                r.LineCount, r.SubtotalPaisa, r.DiscountPaisa, r.TotalPaisa,
                r.CompletedAtUtc, r.IsVoided, r.VoidReason))
            .ToList();

        return new PagedResult<HistoryRow>(items, total);
    }

    public async Task<SalesSummary> SummariseAsync(
        OrderHistoryFilter filter, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Voided orders are counted in, not filtered out — the whole point of these cards is
        // that the reversal is visible next to the gross. VoidedOnly is dropped for the same
        // reason: cards describing only the reversals cannot show what they were reversed
        // against, which is the one comparison they exist to make.
        var query = Filtered(db, filter with { IncludeVoided = true, VoidedOnly = false });

        var rows = await query
            .Select(o => new { o.TotalPaisa, o.DiscountPaisa, o.IsVoided })
            .ToListAsync(ct);

        return new SalesSummary(
            rows.Count,
            rows.Sum(r => r.TotalPaisa),
            rows.Count(r => r.IsVoided),
            rows.Where(r => r.IsVoided).Sum(r => r.TotalPaisa),
            rows.Sum(r => r.DiscountPaisa));
    }

    /// <summary>
    /// Everything reversed *during* a given day, keyed on <c>voided_business_day_id</c>.
    ///
    /// A different question from what the history table's "voided only" toggle answers — that
    /// narrows the current filter to voided sales, keyed on the sale's own day. This one is the
    /// audit view: the screen where an owner reconciles a summary they printed before a void.
    /// Not wired to a page yet.
    /// </summary>
    public async Task<IReadOnlyList<HistoryRow>> ListVoidsAsync(
        int? voidedOnBusinessDayId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<CustomerOrder>().AsNoTracking().Where(o => o.IsVoided);

        if (voidedOnBusinessDayId is not null)
        {
            query = query.Where(o => o.VoidedBusinessDayId == voidedOnBusinessDayId);
        }

        var rows = await query
            .OrderByDescending(o => o.VoidedAtUtc)
            .Select(o => new
            {
                o.Id,
                o.OrderNum,
                o.BusinessDay.BusinessDate,
                o.OrderType,
                Placement = o.OrderType == OrderType.TakeAway
                    ? "Take-away"
                    : o.DiningTable != null
                        ? o.DiningTable.Area.Prefix + o.DiningTable.Name
                        : o.Area!.Name,
                o.TakenByUserId,
                LineCount = o.Items.Count(l => !l.IsVoided && l.LineType != LineType.DealComponent),
                o.SubtotalPaisa,
                o.DiscountPaisa,
                o.TotalPaisa,
                o.VoidedAtUtc,
                o.VoidReason
            })
            .ToListAsync(ct);

        var names = await ResolveNamesAsync(db, rows.Select(r => r.TakenByUserId), ct);

        return rows
            .Select(r => new HistoryRow(
                r.Id, r.OrderNum, r.BusinessDate, r.OrderType, r.Placement,
                names.GetValueOrDefault(r.TakenByUserId, ""),
                r.LineCount, r.SubtotalPaisa, r.DiscountPaisa, r.TotalPaisa,
                r.VoidedAtUtc, true, r.VoidReason))
            .ToList();
    }

    /// <summary>
    /// Waiters who actually appear in the history, newest activity first. Listing every user
    /// instead would fill the picker with people who have never taken an order.
    /// </summary>
    public async Task<IReadOnlyList<FilterOption>> ListWaitersAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var rows = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Completed)
            .GroupBy(o => o.TakenByUserId)
            .Select(g => new { UserId = g.Key, Orders = g.Count() })
            .ToListAsync(ct);

        if (rows.Count == 0) return [];

        var ids = rows.Select(r => r.UserId).ToList();

        var names = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.UserName })
            .ToListAsync(ct);

        var byId = names.ToDictionary(u => u.Id, u => u.UserName ?? "");

        return rows
            .Select(r => new FilterOption(
                r.UserId,
                byId.GetValueOrDefault(r.UserId, "Unknown"),
                $"{r.Orders} {(r.Orders == 1 ? "bill" : "bills")}"))
            .OrderByDescending(o => o.Detail)
            .ThenBy(o => o.Label)
            .ToList();
    }

    /// <summary>
    /// Every area, inactive ones included: history keeps pointing at an area long after it has
    /// been hidden, and filtering it out would make those bills unreachable.
    /// </summary>
    public async Task<IReadOnlyList<FilterOption>> ListAreasAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<Area>().AsNoTracking()
            .OrderBy(a => a.SortOrder)
            .ThenBy(a => a.Name)
            .Select(a => new FilterOption(
                a.Id.ToString(),
                a.Name,
                a.IsActive ? a.Prefix : a.Prefix + " · hidden"))
            .ToListAsync(ct);
    }

    /// <summary>Days with at least one order, newest first, for the day filter.</summary>
    public async Task<IReadOnlyList<(int Id, DateOnly Date, bool IsOpen)>> ListDaysAsync(
        int take = 60, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<BusinessDay>().AsNoTracking()
            .OrderByDescending(d => d.OpenedAtUtc)
            .Take(take)
            .Select(d => new ValueTuple<int, DateOnly, bool>(
                d.Id, d.BusinessDate, d.Status == BusinessDayStatus.Open))
            .ToListAsync(ct);
    }

    private static IQueryable<CustomerOrder> Filtered(AppDbContext db, OrderHistoryFilter filter)
    {
        // Completed only. Cancelled orders never appeared in sales and belong nowhere near a
        // revenue table.
        var query = db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Completed);

        if (!filter.IncludeVoided)
        {
            query = query.Where(o => !o.IsVoided);
        }

        if (filter.BusinessDayId is not null)
        {
            query = query.Where(o => o.BusinessDayId == filter.BusinessDayId);
        }

        if (filter.From is not null)
        {
            query = query.Where(o => o.BusinessDay.BusinessDate >= filter.From);
        }

        if (filter.To is not null)
        {
            query = query.Where(o => o.BusinessDay.BusinessDate <= filter.To);
        }

        if (filter.OrderType is not null)
        {
            query = query.Where(o => o.OrderType == filter.OrderType);
        }

        // Where the order *ended up*, not where it started — a table move reattributes it, and
        // sales-by-area has to agree with this screen.
        if (filter.AreaId is not null)
        {
            query = query.Where(o => o.AreaId == filter.AreaId);
        }

        if (filter.VoidedOnly)
        {
            query = query.Where(o => o.IsVoided);
        }

        if (!string.IsNullOrWhiteSpace(filter.TakenByUserId))
        {
            query = query.Where(o => o.TakenByUserId == filter.TakenByUserId);
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var term = filter.Search.Trim();

            // A bill number is what anyone actually has in hand when they come asking.
            if (int.TryParse(term, out var num))
            {
                query = query.Where(o => o.OrderNum == num);
            }
            else
            {
                var pattern = $"%{term}%";

                query = query.Where(o =>
                    o.Items.Any(l => l.ItemNameSnapshot != null
                        && EF.Functions.ILike(l.ItemNameSnapshot, pattern)));
            }
        }

        return query;
    }

    private static async Task<Dictionary<string, string>> ResolveNamesAsync(
        AppDbContext db, IEnumerable<string> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct().ToList();

        if (ids.Count == 0) return [];

        var rows = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.UserName })
            .ToListAsync(ct);

        return rows.ToDictionary(u => u.Id, u => u.UserName ?? "");
    }
}
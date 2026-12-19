using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Components.Common;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>Filters on the recycle bin. Both optional.</summary>
/// <param name="ByUserId">Who cancelled the order, or who voided the item.</param>
public sealed record RecycleBinFilter(int? BusinessDayId = null, string? ByUserId = null);

public sealed record CancelledRow(
    int Id,
    int OrderNum,
    DateOnly BusinessDate,
    string PlacementLabel,
    string WaiterName,
    DateTime CancelledAtUtc,
    string CancelledByName,
    string? CancelReason,
    int LineCount,
    int TotalPaisa,
    bool WasConfirmed,
    string? StageName,
    bool KitchenSawIt,
    string? RestoreBlockedReason)
{
    public string TotalText => Money.Format(TotalPaisa);

    /// <summary>
    /// The cheap pre-check, for the button. The admin service checks everything again, under a
    /// lock, when the restore is actually asked for.
    /// </summary>
    public bool CanRestore => RestoreBlockedReason is null;
}

public sealed record VoidedItemRow(
    int Id,
    int OrderNum,
    DateOnly BusinessDate,
    string ItemLabel,
    int VoidedQuantity,
    int Quantity,
    bool IsWholeLine,
    string VoidedByName,
    DateTime? VoidedAtUtc,
    string? VoidReason);

/// <summary>
/// Cancelled orders, and items cancelled off orders that still stand.
///
/// Kept apart from <see cref="OrderHistoryService"/> on purpose: history is paid orders and
/// money, and a cancelled order never carried any. Mixing the two would put rows with no sale
/// behind them beside the totals.
/// </summary>
public sealed class RecycleBinQueryService(IDbContextFactory<AppDbContext> factory)
{
    public async Task<IReadOnlyList<CancelledRow>> ListCancelledAsync(
        RecycleBinFilter filter, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Cancelled);

        if (filter.BusinessDayId is not null)
        {
            query = query.Where(o => o.BusinessDayId == filter.BusinessDayId);
        }

        if (!string.IsNullOrWhiteSpace(filter.ByUserId))
        {
            query = query.Where(o => o.CancelledByUserId == filter.ByUserId);
        }

        var rows = await query
            .OrderByDescending(o => o.CancelledAtUtc)
            .Select(o => new
            {
                o.Id,
                o.OrderNum,
                o.BusinessDay.BusinessDate,
                DayOpen = o.BusinessDay.Status == BusinessDayStatus.Open,
                Placement = o.OrderType == OrderType.TakeAway
                    ? "Take-away"
                    : o.DiningTable != null
                        ? o.DiningTable.Area.Prefix + o.DiningTable.Name
                        : o.Area != null ? o.Area.Name : "Dine-in",
                o.TakenByUserId,
                o.AssignedWaiterUserId,
                CancelledAtUtc = o.CancelledAtUtc!.Value,
                CancelledByUserId = o.CancelledByUserId!,
                o.CancelReason,
                LineCount = o.Items.Count(l => !l.IsVoided && l.LineType != LineType.DealComponent),
                o.TotalPaisa,
                WasConfirmed = o.ConfirmedAtUtc != null,
                StageName = o.OrderStage != null ? o.OrderStage.Name : null,
                KitchenLines = o.Items.Any(l => l.KotPrintedAtUtc != null
                    && !l.IsVoided && l.SendsToKitchen)
            })
            .ToListAsync(ct);

        if (rows.Count == 0) return [];

        var assignOn = await AssignOnAsync(db, ct);

        var names = await ResolveNamesAsync(db,
            rows.Select(r => r.TakenByUserId)
                .Concat(rows.Select(r => r.AssignedWaiterUserId).OfType<string>())
                .Concat(rows.Select(r => r.CancelledByUserId)),
            ct);

        var waiterIds = await OrderWaiterName.WaiterIdsAsync(db, rows.Select(r => r.TakenByUserId), ct);

        return rows
            .Select(r => new CancelledRow(
                r.Id, r.OrderNum, r.BusinessDate, r.Placement,
                OrderWaiterName.For(
                    r.AssignedWaiterUserId is null ? null : names.GetValueOrDefault(r.AssignedWaiterUserId, ""),
                    names.GetValueOrDefault(r.TakenByUserId, ""),
                    waiterIds.Contains(r.TakenByUserId),
                    assignOn),
                r.CancelledAtUtc,
                names.GetValueOrDefault(r.CancelledByUserId, "Unknown"),
                r.CancelReason,
                r.LineCount,
                r.TotalPaisa,
                r.WasConfirmed,
                r.StageName,
                r.WasConfirmed && r.KitchenLines,
                !r.DayOpen
                    ? "Only orders from the open business day can be restored."
                    : r.LineCount == 0
                        ? "Every item on this order was cancelled, so there's nothing to restore."
                        : null))
            .ToList();
    }

    /// <summary>
    /// Lines cancelled off orders that were not themselves cancelled. A cancelled order's lines
    /// are already in the orders list; listing them here too would count them twice.
    ///
    /// Deal components are left out: a deal is cancelled whole, and its header is the row.
    /// </summary>
    public async Task<IReadOnlyList<VoidedItemRow>> ListVoidedItemsAsync(
        RecycleBinFilter filter, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<OrderItem>().AsNoTracking()
            .Where(l => (l.IsVoided || l.VoidedQuantity > 0)
                && l.LineType != LineType.DealComponent
                && l.Order.Status != OrderStatus.Cancelled);

        if (filter.BusinessDayId is not null)
        {
            query = query.Where(l => l.Order.BusinessDayId == filter.BusinessDayId);
        }

        if (!string.IsNullOrWhiteSpace(filter.ByUserId))
        {
            query = query.Where(l => l.VoidedByUserId == filter.ByUserId);
        }

        var rows = await query
            .OrderByDescending(l => l.VoidedAtUtc)
            .Select(l => new
            {
                l.Id,
                l.Order.OrderNum,
                l.Order.BusinessDay.BusinessDate,
                Name = l.LineType == LineType.DealHeader ? l.DealNameSnapshot : l.ItemNameSnapshot,
                l.VariantNameSnapshot,
                l.IsVoided,
                l.Quantity,
                l.VoidedQuantity,
                l.VoidedByUserId,
                l.VoidedAtUtc,
                l.VoidReason
            })
            .ToListAsync(ct);

        if (rows.Count == 0) return [];

        var names = await ResolveNamesAsync(db, rows.Select(r => r.VoidedByUserId).OfType<string>(), ct);

        return rows
            .Select(r => new VoidedItemRow(
                r.Id,
                r.OrderNum,
                r.BusinessDate,
                string.IsNullOrWhiteSpace(r.VariantNameSnapshot)
                    ? r.Name ?? ""
                    : $"{r.Name} ({r.VariantNameSnapshot})",
                // A whole-line void leaves VoidedQuantity where an earlier partial cancel put it,
                // so the whole quantity is what is gone.
                r.IsVoided ? r.Quantity : r.VoidedQuantity,
                r.Quantity,
                r.IsVoided,
                r.VoidedByUserId is null ? "Unknown" : names.GetValueOrDefault(r.VoidedByUserId, "Unknown"),
                r.VoidedAtUtc,
                r.VoidReason))
            .ToList();
    }

    /// <summary>
    /// People who have cancelled an order, for the filter. Only those who actually appear, as
    /// history does with its waiters.
    /// </summary>
    public async Task<IReadOnlyList<FilterOption>> ListCancellersAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var ids = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Cancelled && o.CancelledByUserId != null)
            .Select(o => o.CancelledByUserId!)
            .Distinct()
            .ToListAsync(ct);

        return await OptionsAsync(db, ids, ct);
    }

    /// <summary>People who have cancelled an item off an order that still stands.</summary>
    public async Task<IReadOnlyList<FilterOption>> ListVoidersAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var ids = await db.Set<OrderItem>().AsNoTracking()
            .Where(l => (l.IsVoided || l.VoidedQuantity > 0)
                && l.VoidedByUserId != null
                && l.Order.Status != OrderStatus.Cancelled)
            .Select(l => l.VoidedByUserId!)
            .Distinct()
            .ToListAsync(ct);

        return await OptionsAsync(db, ids, ct);
    }

    private static async Task<IReadOnlyList<FilterOption>> OptionsAsync(
        AppDbContext db, List<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];

        var names = await ResolveNamesAsync(db, ids, ct);

        return ids
            .Select(id => new FilterOption(id, names.GetValueOrDefault(id, "Unknown")))
            .OrderBy(o => o.Label)
            .ToList();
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

    private static async Task<bool> AssignOnAsync(AppDbContext db, CancellationToken ct) =>
        await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);
}

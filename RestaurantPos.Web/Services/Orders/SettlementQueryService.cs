using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// The open business day's orders, grouped by who brings the cash to the owner.
///
/// Only the open day: rollover refuses while any order is live, so nothing unpaid can be sitting
/// on an older one.
/// </summary>
public sealed class SettlementQueryService(IDbContextFactory<AppDbContext> factory)
{
    public async Task<SettlementBoard?> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var day = await db.Set<BusinessDay>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Status == BusinessDayStatus.Open, ct);

        if (day is null) return null;

        // Cancelled orders never carried money, so they have no place on a cash screen.
        var rows = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.BusinessDayId == day.Id && o.Status != OrderStatus.Cancelled)
            .Select(o => new
            {
                o.Id,
                o.OrderNum,
                o.CreatedAtUtc,
                o.OrderType,
                Placement = o.OrderType == OrderType.TakeAway
                    ? "Take-away"
                    : o.DiningTable != null
                        ? o.DiningTable.Area.Prefix + o.DiningTable.Name
                        : o.Area != null ? o.Area.Name : "Dine-in",
                o.TakenByUserId,
                o.AssignedWaiterUserId,
                o.TotalPaisa,
                o.Status,
                o.OrderStageId,
                StageName = o.OrderStage != null ? o.OrderStage.Name : null,
                o.IsVoided,
                HasLines = o.Items.Any(l => !l.IsVoided)
            })
            .ToListAsync(ct);

        if (rows.Count == 0) return new SettlementBoard(day.Id, day.BusinessDate, []);

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        var waiterIds = await OrderWaiterName.WaiterIdsAsync(db, rows.Select(r => r.TakenByUserId), ct);

        var keyed = rows
            .Select(r => new
            {
                Key = OrderWaiterName.GroupKeyFor(
                    r.AssignedWaiterUserId, r.TakenByUserId, waiterIds.Contains(r.TakenByUserId), assignOn),
                Row = new SettlementOrderRow(
                    r.Id, r.OrderNum, r.CreatedAtUtc, r.OrderType, r.Placement, r.TotalPaisa,
                    r.Status, r.OrderStageId, r.StageName, r.IsVoided, r.HasLines)
            })
            .ToList();

        var ids = keyed.Select(k => k.Key.UserId).Distinct().ToList();

        // Display names, as the day report prints them, so the two screens read the same.
        var names = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);

        var groups = keyed
            .GroupBy(k => k.Key)
            .Select(g => new SettlementGroup(
                g.Key,
                g.Key.DisplayName(names.GetValueOrDefault(g.Key.UserId, "—")),
                g.Select(k => k.Row).OrderBy(o => o.OrderNum).ToList()))
            // Whoever still owes the most is who the owner needs to see first.
            .OrderByDescending(g => g.UnpaidPaisa)
            .ThenBy(g => g.Name)
            .ToList();

        return new SettlementBoard(day.Id, day.BusinessDate, groups);
    }
}

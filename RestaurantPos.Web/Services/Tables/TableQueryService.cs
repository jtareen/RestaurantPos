using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Tables;

/// <summary>Reads only. Writes live in <see cref="TableAdminService"/>.</summary>
public sealed class TableQueryService(
    IDbContextFactory<AppDbContext> factory,
    ILiveOrderProbe liveOrders)
{
    public async Task<IReadOnlyList<TableRow>> ListAsync(
        int areaId, bool includeInactive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<DiningTable>().AsNoTracking().Where(t => t.AreaId == areaId);

        if (!includeInactive)
        {
            query = query.Where(t => t.IsActive);
        }

        var rows = await query
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.Name)
            .Select(t => new
            {
                t.Id,
                t.AreaId,
                t.Area.Prefix,
                t.Name,
                t.IsActive,
                t.SortOrder,
                WaiterCount = t.TableWaiters.Count()
            })
            .ToListAsync(ct);

        // One probe call for the whole area, not one per tile.
        var live = await liveOrders.TablesWithLiveOrdersAsync(areaId, ct);

        return rows
            .Select(t => new TableRow(
                t.Id, t.AreaId, t.Prefix, t.Name, t.IsActive, t.SortOrder, live.Contains(t.Id),
                t.WaiterCount))
            .ToList();
    }

    public async Task<IReadOnlyList<string>> ListWaiterIdsAsync(
        int tableId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<DiningTableWaiter>().AsNoTracking()
            .Where(x => x.DiningTableId == tableId)
            .Select(x => x.WaiterId)
            .ToListAsync(ct);
    }
}
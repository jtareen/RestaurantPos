using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Tables;

public sealed record BoardWaiter(string Id, string Name);

public sealed record TableWaiterPair(int TableId, string WaiterId);

/// <summary>Who serves which table, for the POS screen that lists tables by waiter.</summary>
public sealed record WaiterTableBoard(
    IReadOnlyList<BoardWaiter> Waiters,
    IReadOnlyList<TableWaiterPair> Assignments);

/// <summary>
/// Reads only. One call for the whole floor, because the POS reloads this on every board change
/// and asking table by table would be a query per tile each time.
/// </summary>
public sealed class WaiterTableQueryService(IDbContextFactory<AppDbContext> factory)
{
    public async Task<WaiterTableBoard> GetAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Active waiters only, by the same rule the waiter picker uses, so a waiter who has left
        // never gets a row and their tables fall back to Unassigned.
        var waiters = await OrderAdminService.AssignableWaiters(db)
            .OrderBy(u => u.DisplayName)
            .ThenBy(u => u.Id)
            .Select(u => new BoardWaiter(u.Id, u.DisplayName))
            .ToListAsync(ct);

        var assignments = await db.Set<DiningTableWaiter>().AsNoTracking()
            .Where(x => x.DiningTable.IsActive)
            .Select(x => new TableWaiterPair(x.DiningTableId, x.WaiterId))
            .ToListAsync(ct);

        return new WaiterTableBoard(waiters, assignments);
    }
}

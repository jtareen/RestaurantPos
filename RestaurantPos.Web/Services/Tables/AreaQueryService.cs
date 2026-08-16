using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Web.Services.Tables;

/// <summary>
/// Reads only. Writes live in <see cref="AreaAdminService"/> — the split keeps the gates and
/// the validation in one file instead of scattered across every caller that needs a list.
/// </summary>
public sealed class AreaQueryService(IDbContextFactory<AppDbContext> factory)
{
    /// <param name="includeInactive">
    /// Soft-deleted areas are still rows. The management screen can show them so they can be
    /// restored; every other caller wants active only.
    /// </param>
    public async Task<IReadOnlyList<AreaRow>> ListAsync(
        bool includeInactive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<Area>().AsNoTracking();

        if (!includeInactive)
        {
            query = query.Where(a => a.IsActive);
        }

        // Name is the tie-break because sort_order defaults to 0 for anything created before
        // the first reorder, and an unstable list order makes the reorder buttons feel broken.
        return await query
            .OrderBy(a => a.SortOrder)
            .ThenBy(a => a.Name)
            .Select(a => new AreaRow(
                a.Id,
                a.Name,
                a.Prefix,
                a.IsActive,
                a.SortOrder,
                a.DiningTables.Count(t => t.IsActive),
                a.AreaWaiters.Count()))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<string>> ListWaiterIdsAsync(
        int areaId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<AreaWaiter>().AsNoTracking()
            .Where(x => x.AreaId == areaId)
            .Select(x => x.WaiterId)
            .ToListAsync(ct);
    }
}
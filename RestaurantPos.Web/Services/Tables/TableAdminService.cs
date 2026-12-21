using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Identity;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Tables;

/// <summary>All writes to <c>dining_table</c> and <c>dining_table_waiter</c>, gates included.</summary>
public sealed class TableAdminService(
    IDbContextFactory<AppDbContext> factory,
    ILiveOrderProbe liveOrders,
    UserManager<ApplicationUser> users,
    ILogger<TableAdminService> logger)
{
    private const int MaxNameLength = 30;

    /// <summary>Guardrail on bulk creation — a typo in the range should not create 9,000 rows.</summary>
    public const int MaxBulkCount = 100;

    // ---- create ----

    public async Task<OperationResult> CreateAsync(
        int areaId, string name, CancellationToken ct = default)
    {
        var trimmed = (name ?? "").Trim();

        var invalid = ValidateName(trimmed);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var area = await db.Set<Area>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == areaId, ct);

        if (area is null) return AreaNotFound;
        if (!area.IsActive) return AreaInactive;

        if (await NameTakenAsync(db, areaId, trimmed, excludeId: null, ct))
        {
            return DuplicateName(trimmed);
        }

        db.Add(new DiningTable
        {
            AreaId = areaId,
            Name = trimmed,
            IsActive = true,
            SortOrder = await NextSortOrderAsync(db, areaId, ct),
            CreatedAtUtc = DateTime.UtcNow
        });

        return await SaveAsync(db, ct);
    }

    /// <summary>
    /// "Add tables 1 to 12 to Garden" — the common setup action, and the one people otherwise
    /// do twelve times. Names that already exist in the area are skipped rather than failing
    /// the batch, since a partial range is the usual reason for running this twice.
    /// </summary>
    public async Task<BulkCreateOutcome> CreateRangeAsync(
        int areaId, int from, int to, CancellationToken ct = default)
    {
        if (from < 0 || to < from)
        {
            return new BulkCreateOutcome(
                OperationResult.Fail("InvalidRange", "The last number must be the same or higher than the first."),
                0, 0);
        }

        var count = to - from + 1;

        if (count > MaxBulkCount)
        {
            return new BulkCreateOutcome(
                OperationResult.Fail("InvalidRange", $"That range makes {count} tables. Add at most {MaxBulkCount} at a time."),
                0, 0);
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var area = await db.Set<Area>().AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == areaId, ct);

        if (area is null) return new BulkCreateOutcome(AreaNotFound, 0, 0);
        if (!area.IsActive) return new BulkCreateOutcome(AreaInactive, 0, 0);

        // Hidden tables still hold their name — ux_dining_table_area_name covers them.
        var taken = (await db.Set<DiningTable>().AsNoTracking()
                .Where(t => t.AreaId == areaId)
                .Select(t => t.Name)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var sortOrder = await NextSortOrderAsync(db, areaId, ct);
        var now = DateTime.UtcNow;
        var created = 0;
        var skipped = 0;

        for (var n = from; n <= to; n++)
        {
            var name = n.ToString();

            if (!taken.Add(name))
            {
                skipped++;
                continue;
            }

            db.Add(new DiningTable
            {
                AreaId = areaId,
                Name = name,
                IsActive = true,
                SortOrder = sortOrder++,
                CreatedAtUtc = now
            });

            created++;
        }

        if (created == 0)
        {
            return new BulkCreateOutcome(
                OperationResult.Fail("InvalidRange", "Every table in that range already exists."),
                0, skipped);
        }

        return new BulkCreateOutcome(await SaveAsync(db, ct), created, skipped);
    }

    // ---- update ----

    public async Task<OperationResult> UpdateAsync(
        int id, string name, CancellationToken ct = default)
    {
        var trimmed = (name ?? "").Trim();

        var invalid = ValidateName(trimmed);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var table = await db.Set<DiningTable>().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (table is null) return NotFound;

        if (string.Equals(table.Name, trimmed, StringComparison.Ordinal))
        {
            return OperationResult.Success;
        }

        if (await NameTakenAsync(db, table.AreaId, trimmed, excludeId: id, ct))
        {
            return DuplicateName(trimmed);
        }

        // Display only. Orders keep pointing at the id, so renaming rewrites nothing.
        table.Name = trimmed;
        table.UpdatedAtUtc = DateTime.UtcNow;

        return await SaveAsync(db, ct);
    }

    // ---- soft delete / restore ----

    public async Task<OperationResult> DeactivateAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var table = await db.Set<DiningTable>().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (table is null) return NotFound;
        if (!table.IsActive) return OperationResult.Success;

        if (await liveOrders.TableHasLiveOrderAsync(id, ct))
        {
            return HasLiveOrder;
        }

        // Soft only. Orders reference tables with Restrict, so a hard delete would throw the
        // moment the table had ever been used — and it would take its history with it.
        table.IsActive = false;
        table.UpdatedAtUtc = DateTime.UtcNow;

        return await SaveAsync(db, ct);
    }

    public async Task<OperationResult> ActivateAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var table = await db.Set<DiningTable>()
            .Include(t => t.Area)
            .FirstOrDefaultAsync(t => t.Id == id, ct);

        if (table is null) return NotFound;
        if (table.IsActive) return OperationResult.Success;

        if (!table.Area.IsActive)
        {
            return OperationResult.Fail(
                "AreaInactive", "Restore the area first — a table in a hidden area has nowhere to show.");
        }

        table.IsActive = true;
        table.UpdatedAtUtc = DateTime.UtcNow;

        return await SaveAsync(db, ct);
    }

    // ---- ordering ----

    /// <param name="includeInactive">Must match what the grid is showing. See AreaAdminService.MoveAsync.</param>
    public async Task<OperationResult> MoveAsync(
        int id, bool up, bool includeInactive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var table = await db.Set<DiningTable>().AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, ct);

        if (table is null) return NotFound;

        var all = await db.Set<DiningTable>()
            .Where(t => t.AreaId == table.AreaId)
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.Name)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].SortOrder == i) continue;

            all[i].SortOrder = i;
            all[i].UpdatedAtUtc = now;
        }

        var view = includeInactive ? all : all.Where(t => t.IsActive).ToList();

        var index = view.FindIndex(t => t.Id == id);
        if (index < 0) return NotFound;

        var swap = up ? index - 1 : index + 1;

        if (swap >= 0 && swap < view.Count)
        {
            (view[index].SortOrder, view[swap].SortOrder) =
                (view[swap].SortOrder, view[index].SortOrder);

            view[index].UpdatedAtUtc = now;
            view[swap].UpdatedAtUtc = now;
        }

        return await SaveAsync(db, ct);
    }

    // ---- waiter assignment ----

    /// <summary>
    /// Replaces the table's own waiter list, by the same rules as
    /// <see cref="AreaAdminService.SetWaitersAsync"/>. An empty list hands the table back to its
    /// area's waiters. Orders already on the table keep the waiter they have.
    /// </summary>
    public async Task<OperationResult> SetWaitersAsync(
        int tableId, IReadOnlyCollection<string> waiterIds, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var table = await db.Set<DiningTable>().AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == tableId, ct);

        if (table is null) return NotFound;

        // Covers a hidden area too: hiding one hides its tables with it.
        if (!table.IsActive)
        {
            return OperationResult.Fail(
                "TableInactive", "Restore this table before assigning waiters to it.");
        }

        var wanted = new HashSet<string>(waiterIds, StringComparer.Ordinal);

        // The database cannot express "this id holds the Waiter role", so it is checked here
        // or not at all.
        foreach (var waiterId in wanted)
        {
            var user = await users.FindByIdAsync(waiterId);

            if (user is null || !await users.IsInRoleAsync(user, AreaAdminService.WaiterRole))
            {
                return OperationResult.Fail(
                    "NotAWaiter", "One of those users is no longer a waiter. Reopen this and try again.");
            }
        }

        var existing = await db.Set<DiningTableWaiter>()
            .Where(x => x.DiningTableId == tableId)
            .ToListAsync(ct);

        var current = existing.Select(x => x.WaiterId).ToHashSet(StringComparer.Ordinal);

        db.RemoveRange(existing.Where(x => !wanted.Contains(x.WaiterId)));

        db.AddRange(wanted
            .Where(id => !current.Contains(id))
            .Select(id => new DiningTableWaiter { DiningTableId = tableId, WaiterId = id }));

        return await SaveAsync(db, ct);
    }

    // ---- helpers ----

    private static OperationResult NotFound =>
        OperationResult.Fail("TableNotFound", "That table no longer exists. Refresh the page.");

    private static OperationResult AreaNotFound =>
        OperationResult.Fail("AreaNotFound", "That area no longer exists. Refresh the page.");

    private static OperationResult AreaInactive =>
        OperationResult.Fail("AreaInactive", "That area is hidden. Restore it first.");

    private static OperationResult HasLiveOrder =>
        OperationResult.Fail("TableHasLiveOrder", "This table has an active order.");

    private static OperationResult DuplicateName(string name) =>
        OperationResult.Fail("DuplicateTableName", $"This area already has a table called {name}.");

    private static OperationResult? ValidateName(string name)
    {
        if (name.Length == 0)
        {
            return OperationResult.Fail("NameRequired", "Enter a name.");
        }

        if (name.Length > MaxNameLength)
        {
            return OperationResult.Fail(
                "NameRequired", $"Name must be {MaxNameLength} characters or fewer.");
        }

        return null;
    }

    private static async Task<bool> NameTakenAsync(
        AppDbContext db, int areaId, string name, int? excludeId, CancellationToken ct)
    {
        var lowered = name.ToLower();

        return await db.Set<DiningTable>().AsNoTracking()
            .AnyAsync(t => t.AreaId == areaId
                           && t.Name.ToLower() == lowered
                           && (excludeId == null || t.Id != excludeId), ct);
    }

    private static async Task<int> NextSortOrderAsync(
        AppDbContext db, int areaId, CancellationToken ct)
    {
        var last = await db.Set<DiningTable>()
            .Where(t => t.AreaId == areaId)
            .Select(t => (int?)t.SortOrder)
            .MaxAsync(ct) ?? -1;

        return last + 1;
    }

    private async Task<OperationResult> SaveAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return OperationResult.Success;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" } pg)
        {
            logger.LogWarning(ex, "Unique violation on {Constraint}", pg.ConstraintName);

            return pg.ConstraintName == "ux_dining_table_area_name"
                ? OperationResult.Fail("DuplicateTableName", "This area already has a table with that name.")
                : OperationResult.Fail("Conflict", "Someone else changed this first. Refresh and try again.");
        }
    }
}
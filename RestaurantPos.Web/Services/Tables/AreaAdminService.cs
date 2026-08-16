using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Identity;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Tables;

/// <summary>
/// All writes to <c>area</c> and <c>area_waiter</c>. Every lifecycle gate lives here rather
/// than in the page, so a second caller (an import, an API) cannot skip one.
/// </summary>
public sealed class AreaAdminService(
    IDbContextFactory<AppDbContext> factory,
    ILiveOrderProbe liveOrders,
    UserManager<ApplicationUser> users,
    ILogger<AreaAdminService> logger)
{
    public const string WaiterRole = "Waiter";

    private const int MaxNameLength = 50;
    private const int MaxPrefixLength = 5;

    // ---- create / update ----

    public async Task<OperationResult> CreateAsync(
        string name, string prefix, CancellationToken ct = default)
    {
        var input = Normalise(name, prefix);
        if (input.Error is not null) return input.Error;

        await using var db = await factory.CreateDbContextAsync(ct);

        var clash = await FindClashAsync(db, input.Name, input.Prefix, excludeId: null, ct);
        if (clash is not null) return clash;

        // New areas land at the end of the tab strip.
        var last = await db.Set<Area>().Select(a => (int?)a.SortOrder).MaxAsync(ct) ?? -1;

        db.Add(new Area
        {
            Name = input.Name,
            Prefix = input.Prefix,
            IsActive = true,
            SortOrder = last + 1,
            CreatedAtUtc = DateTime.UtcNow
        });

        return await SaveAsync(db, ct);
    }

    /// <summary>
    /// Name and prefix stay editable forever — orders reference the area by id and snapshot
    /// nothing from it, so no amount of history can freeze these fields. Changing the prefix
    /// silently renames every table code in the area; the page warns before calling this.
    /// </summary>
    public async Task<OperationResult> UpdateAsync(
        int id, string name, string prefix, CancellationToken ct = default)
    {
        var input = Normalise(name, prefix);
        if (input.Error is not null) return input.Error;

        await using var db = await factory.CreateDbContextAsync(ct);

        var area = await db.Set<Area>().FirstOrDefaultAsync(a => a.Id == id, ct);
        if (area is null) return NotFound;

        var clash = await FindClashAsync(db, input.Name, input.Prefix, excludeId: id, ct);
        if (clash is not null) return clash;

        if (area.Name == input.Name && area.Prefix == input.Prefix)
        {
            return OperationResult.Success;
        }

        area.Name = input.Name;
        area.Prefix = input.Prefix;
        area.UpdatedAtUtc = DateTime.UtcNow;

        return await SaveAsync(db, ct);
    }

    // ---- soft delete / restore ----

    /// <summary>
    /// Soft delete. Areas are never hard-deleted: orders point at them with Restrict, and the
    /// row still has to render on last month's report. Cascades to the area's tables, because
    /// a visible table in a hidden area is unreachable.
    /// </summary>
    public async Task<OperationResult> DeactivateAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var area = await db.Set<Area>().FirstOrDefaultAsync(a => a.Id == id, ct);
        if (area is null) return NotFound;
        if (!area.IsActive) return OperationResult.Success;

        // Covers table-level orders in the area and area-level orders alike.
        if (await liveOrders.AreaHasLiveOrdersAsync(id, ct))
        {
            return OperationResult.Fail(
                "AreaHasLiveOrders", "Close all live orders in this area first.");
        }

        var now = DateTime.UtcNow;

        area.IsActive = false;
        area.UpdatedAtUtc = now;

        var tables = await db.Set<DiningTable>()
            .Where(t => t.AreaId == id && t.IsActive)
            .ToListAsync(ct);

        foreach (var table in tables)
        {
            table.IsActive = false;
            table.UpdatedAtUtc = now;
        }

        // area_waiter rows are left alone on purpose — restoring the area restores the
        // previous assignments instead of making the owner rebuild them.
        return await SaveAsync(db, ct);
    }

    /// <param name="restoreTables">
    /// Deactivation hides tables without recording which of them were already hidden, so
    /// restoring them is opt-in rather than automatic.
    /// </param>
    public async Task<OperationResult> ActivateAsync(
        int id, bool restoreTables, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var area = await db.Set<Area>().FirstOrDefaultAsync(a => a.Id == id, ct);
        if (area is null) return NotFound;
        if (area.IsActive) return OperationResult.Success;

        // Unreachable today: ux_area_name and ux_area_prefix are global, so a hidden area
        // still owns its name and nothing can have taken it. The check stays because the day
        // those indexes become partial (WHERE is_active) this becomes the path that forces a
        // rename, and the rule is cheaper to keep than to remember.
        var clash = await FindClashAsync(db, area.Name, area.Prefix, excludeId: id, ct);
        if (clash is not null) return clash;

        var now = DateTime.UtcNow;

        area.IsActive = true;
        area.UpdatedAtUtc = now;

        if (restoreTables)
        {
            var tables = await db.Set<DiningTable>()
                .Where(t => t.AreaId == id && !t.IsActive)
                .ToListAsync(ct);

            foreach (var table in tables)
            {
                table.IsActive = true;
                table.UpdatedAtUtc = now;
            }
        }

        return await SaveAsync(db, ct);
    }

    // ---- ordering ----

    /// <summary>
    /// Swaps an area with its neighbour in the list the user is looking at.
    /// </summary>
    /// <param name="includeInactive">
    /// Must match what the screen is showing. Otherwise "move up" appears to do nothing
    /// whenever the neighbour above is a hidden area the user cannot see.
    /// </param>
    public async Task<OperationResult> MoveAsync(
        int id, bool up, bool includeInactive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var all = await db.Set<Area>()
            .OrderBy(a => a.SortOrder)
            .ThenBy(a => a.Name)
            .ToListAsync(ct);

        // Everything created before the first reorder shares sort_order 0, so swapping values
        // is only meaningful after a normalisation pass.
        var now = DateTime.UtcNow;

        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].SortOrder == i) continue;

            all[i].SortOrder = i;
            all[i].UpdatedAtUtc = now;
        }

        var view = includeInactive ? all : all.Where(a => a.IsActive).ToList();

        var index = view.FindIndex(a => a.Id == id);
        if (index < 0) return NotFound;

        var target = up ? index - 1 : index + 1;

        if (target >= 0 && target < view.Count)
        {
            (view[index].SortOrder, view[target].SortOrder) =
                (view[target].SortOrder, view[index].SortOrder);

            view[index].UpdatedAtUtc = now;
            view[target].UpdatedAtUtc = now;
        }

        return await SaveAsync(db, ct);
    }

    // ---- waiter assignment ----

    /// <summary>
    /// Replaces the area's waiter list. Removals are hard deletes and are never gated:
    /// unassigning mid-shift must always work. A waiter who loses an assignment keeps every
    /// order they already own — assignment only governs which areas their new-order screen offers.
    /// </summary>
    public async Task<OperationResult> SetWaitersAsync(
        int areaId, IReadOnlyCollection<string> waiterIds, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var area = await db.Set<Area>().FirstOrDefaultAsync(a => a.Id == areaId, ct);
        if (area is null) return NotFound;

        if (!area.IsActive)
        {
            return OperationResult.Fail(
                "AreaInactive", "Restore this area before assigning waiters to it.");
        }

        var wanted = new HashSet<string>(waiterIds, StringComparer.Ordinal);

        // The database cannot express "this id holds the Waiter role", so it is checked here
        // or not at all.
        foreach (var waiterId in wanted)
        {
            var user = await users.FindByIdAsync(waiterId);

            if (user is null || !await users.IsInRoleAsync(user, WaiterRole))
            {
                return OperationResult.Fail(
                    "NotAWaiter", "One of those users is no longer a waiter. Reopen this and try again.");
            }
        }

        var existing = await db.Set<AreaWaiter>()
            .Where(x => x.AreaId == areaId)
            .ToListAsync(ct);

        var current = existing.Select(x => x.WaiterId).ToHashSet(StringComparer.Ordinal);

        db.RemoveRange(existing.Where(x => !wanted.Contains(x.WaiterId)));

        db.AddRange(wanted
            .Where(id => !current.Contains(id))
            .Select(id => new AreaWaiter { AreaId = areaId, WaiterId = id }));

        return await SaveAsync(db, ct);
    }

    // ---- helpers ----

    private static OperationResult NotFound =>
        OperationResult.Fail("AreaNotFound", "That area no longer exists. Refresh the page.");

    private readonly record struct AreaInput(string Name, string Prefix, OperationResult? Error);

    private static AreaInput Normalise(string name, string prefix)
    {
        var trimmedName = (name ?? "").Trim();

        // ck_area_prefix_format requires uppercase with no whitespace. Normalising rather than
        // rejecting means "g " typed on a tablet keyboard still saves as "G".
        var trimmedPrefix = (prefix ?? "").Trim().ToUpperInvariant();

        if (trimmedName.Length == 0)
        {
            return new AreaInput(trimmedName, trimmedPrefix,
                OperationResult.Fail("NameRequired", "Enter a name."));
        }

        if (trimmedName.Length > MaxNameLength)
        {
            return new AreaInput(trimmedName, trimmedPrefix,
                OperationResult.Fail("NameRequired", $"Name must be {MaxNameLength} characters or fewer."));
        }

        if (trimmedPrefix.Length == 0)
        {
            return new AreaInput(trimmedName, trimmedPrefix,
                OperationResult.Fail("PrefixRequired", "Enter a prefix."));
        }

        if (trimmedPrefix.Length > MaxPrefixLength)
        {
            return new AreaInput(trimmedName, trimmedPrefix,
                OperationResult.Fail("InvalidPrefix", $"Prefix must be {MaxPrefixLength} characters or fewer."));
        }

        if (!trimmedPrefix.All(char.IsLetterOrDigit))
        {
            return new AreaInput(trimmedName, trimmedPrefix,
                OperationResult.Fail("InvalidPrefix", "Prefix takes letters and numbers only, with no spaces."));
        }

        return new AreaInput(trimmedName, trimmedPrefix, null);
    }

    /// <summary>
    /// Turns a would-be 23505 into a message on the field that caused it. The unique indexes
    /// cover hidden areas too, so a deactivated "Garden" still owns the name.
    /// </summary>
    private static async Task<OperationResult?> FindClashAsync(
        AppDbContext db, string name, string prefix, int? excludeId, CancellationToken ct)
    {
        var lowered = name.ToLower();

        var clash = await db.Set<Area>().AsNoTracking()
            .Where(a => (excludeId == null || a.Id != excludeId)
                        && (a.Name.ToLower() == lowered || a.Prefix == prefix))
            .Select(a => new { a.Name, a.Prefix, a.IsActive })
            .FirstOrDefaultAsync(ct);

        if (clash is null) return null;

        var hidden = clash.IsActive ? "" : " (currently hidden)";

        return string.Equals(clash.Name, name, StringComparison.OrdinalIgnoreCase)
            ? OperationResult.Fail("DuplicateAreaName", $"An area called {clash.Name} already exists{hidden}.")
            : OperationResult.Fail("DuplicateAreaPrefix", $"Prefix {prefix} belongs to {clash.Name}{hidden}.");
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
            // Two owners on two devices in the same second: the pre-check above lost the race.
            logger.LogWarning(ex, "Unique violation on {Constraint}", pg.ConstraintName);

            return pg.ConstraintName switch
            {
                "ux_area_name" => OperationResult.Fail(
                    "DuplicateAreaName", "An area with this name already exists."),
                "ux_area_prefix" => OperationResult.Fail(
                    "DuplicateAreaPrefix", "That prefix is already in use."),
                _ => OperationResult.Fail(
                    "Conflict", "Someone else changed this first. Refresh and try again.")
            };
        }
    }
}
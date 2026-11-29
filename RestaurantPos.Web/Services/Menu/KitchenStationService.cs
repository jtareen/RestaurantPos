using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Menu;

/// <summary>One kitchen, with the counts that decide whether it may be deleted.</summary>
public sealed record KitchenStationRow(
    int Id,
    string Name,
    int SortOrder,
    int ItemCount,
    int HiddenItemCount);

/// <summary>
/// The kitchens menu items can be sent to.
///
/// Reads and writes in one class, as OrderStageService does: a handful of rows that change a
/// few times in the life of an installation, where a query/admin split would be two files that
/// only ever call each other.
/// </summary>
public sealed class KitchenStationService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    ILogger<KitchenStationService> logger)
{
    private const int MaxNameLength = 40;

    /// <summary>The management list, in the owner's order.</summary>
    public async Task<IReadOnlyList<KitchenStationRow>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<KitchenStation>().AsNoTracking()
            .OrderBy(k => k.SortOrder)
            .ThenBy(k => k.Id)
            .Select(k => new KitchenStationRow(
                k.Id,
                k.Name,
                k.SortOrder,
                k.MenuItems.Count(),
                k.MenuItems.Count(i => !i.IsActive)))
            .ToListAsync(ct);
    }

    // ---- writes ----

    public async Task<OperationResult> CreateAsync(string name, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        name = (name ?? "").Trim();

        var invalid = Validate(name);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        if (await ExistsAsync(db, name, null, ct))
        {
            return OperationResult.Fail("Duplicate", $"There's already a kitchen called {name}.");
        }

        var last = await db.Set<KitchenStation>().MaxAsync(k => (int?)k.SortOrder, ct) ?? -1;

        db.Set<KitchenStation>().Add(new KitchenStation
        {
            Name = name,
            SortOrder = last + 1,
            CreatedAtUtc = DateTime.UtcNow
        });

        return await SaveAsync(db, ct);
    }

    /// <summary>
    /// Renaming is free: items point at the kitchen by id, so they follow it to its new name.
    /// </summary>
    public async Task<OperationResult> RenameAsync(int id, string name, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        name = (name ?? "").Trim();

        var invalid = Validate(name);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var kitchen = await db.Set<KitchenStation>().FirstOrDefaultAsync(k => k.Id == id, ct);

        if (kitchen is null) return NotFound;

        if (await ExistsAsync(db, name, id, ct))
        {
            return OperationResult.Fail("Duplicate", $"There's already a kitchen called {name}.");
        }

        kitchen.Name = name;
        kitchen.UpdatedAtUtc = DateTime.UtcNow;

        return await SaveAsync(db, ct);
    }

    /// <summary>Swaps with its neighbour. Direction is -1 for earlier, 1 for later.</summary>
    public async Task<OperationResult> MoveAsync(int id, int direction, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        await using var db = await factory.CreateDbContextAsync(ct);

        var all = await db.Set<KitchenStation>()
            .OrderBy(k => k.SortOrder)
            .ThenBy(k => k.Id)
            .ToListAsync(ct);

        var index = all.FindIndex(k => k.Id == id);
        var target = index + Math.Sign(direction);

        if (index < 0 || target < 0 || target >= all.Count) return OperationResult.Success;

        // Rewritten as a dense 0..n sequence, so duplicate or gapped sort orders come out clean.
        (all[index], all[target]) = (all[target], all[index]);

        var now = DateTime.UtcNow;

        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].SortOrder == i) continue;

            all[i].SortOrder = i;
            all[i].UpdatedAtUtc = now;
        }

        return await SaveAsync(db, ct);
    }

    /// <summary>
    /// Hard delete, refused while any item points here — hidden ones included, because restoring
    /// a hidden item must not bring it back pointing at nothing. Counted here rather than left to
    /// the FK, so the owner reads how many items to move instead of a database error.
    /// </summary>
    public async Task<OperationResult> DeleteAsync(int id, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        await using var db = await factory.CreateDbContextAsync(ct);

        var kitchen = await db.Set<KitchenStation>().FirstOrDefaultAsync(k => k.Id == id, ct);

        if (kitchen is null) return OperationResult.Success;

        var total = await db.Set<MenuItem>().CountAsync(i => i.KitchenStationId == id, ct);

        if (total > 0)
        {
            var hiddenCount = await db.Set<MenuItem>()
                .CountAsync(i => i.KitchenStationId == id && !i.IsActive, ct);

            var hidden = hiddenCount > 0 ? $" ({hiddenCount} hidden)" : "";

            return OperationResult.Fail(
                "InUse",
                $"{total} menu {(total == 1 ? "item uses" : "items use")} this kitchen{hidden}. " +
                "Choose another kitchen for them first.");
        }

        db.Set<KitchenStation>().Remove(kitchen);

        return await SaveAsync(db, ct);
    }

    // ---- helpers ----

    private static OperationResult NotFound =>
        OperationResult.Fail("NotFound", "That kitchen no longer exists.");

    private static OperationResult? Validate(string name)
    {
        if (name.Length == 0) return OperationResult.Fail("NameRequired", "Enter a name.");

        if (name.Length > MaxNameLength)
        {
            return OperationResult.Fail("NameRequired", $"Name must be {MaxNameLength} characters or fewer.");
        }

        return null;
    }

    private async Task<OperationResult> RequireOwnerAsync()
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        return userId is null || !isOwner
            ? OperationResult.Fail("Forbidden", "Only the owner can change the kitchens.")
            : OperationResult.Success;
    }

    private static async Task<bool> ExistsAsync(
        AppDbContext db, string name, int? excludeId, CancellationToken ct) =>
        await db.Set<KitchenStation>()
            .AnyAsync(k => k.Id != excludeId && EF.Functions.ILike(k.Name, name), ct);

    private async Task<OperationResult> SaveAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return OperationResult.Success;
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Failed to save kitchens");
            return OperationResult.Fail("SaveFailed", "Couldn't save that. Refresh and try again.");
        }
    }
}

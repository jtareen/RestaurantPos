using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>One stage, with the two counts that decide what may be done to it.</summary>
public sealed record OrderStageRow(
    int Id,
    string Name,
    string? Hint,
    int SortOrder,
    bool IsActive,
    bool WaitersMayAdvance,
    int LiveOrderCount,
    bool EverUsed);

/// <summary>
/// The workflow stages an order passes through after being punched.
///
/// Reads and writes in one class rather than the query/admin split used elsewhere: this is a
/// handful of rows that change a few times in the life of an installation, and splitting it
/// would be two files that only ever call each other.
/// </summary>
public sealed class OrderStageService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    ILogger<OrderStageService> logger)
{
    /// <summary>
    /// The board's columns, left to right. Active only — a retired stage still holds history but
    /// must not be somewhere new orders can land.
    /// </summary>
    public async Task<IReadOnlyList<OrderStage>> ListActiveAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<OrderStage>().AsNoTracking()
            .Where(s => s.IsActive)
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Id)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Where a newly punched order lands. Null means nobody has configured a stage, which the
    /// caller must refuse on rather than inventing one.
    /// </summary>
    public async Task<OrderStage?> FirstAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<OrderStage>().AsNoTracking()
            .Where(s => s.IsActive)
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// The stage after this one, or null when this is the last — which is what makes an order
    /// ready to pay rather than ready to advance.
    /// </summary>
    public async Task<OrderStage?> NextAfterAsync(int stageId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var current = await db.Set<OrderStage>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == stageId, ct);

        if (current is null) return null;

        // Ordered by sort then id, so two stages sharing a sort order still have a defined
        // successor rather than an arbitrary one.
        return await db.Set<OrderStage>().AsNoTracking()
            .Where(s => s.IsActive
                && (s.SortOrder > current.SortOrder
                    || (s.SortOrder == current.SortOrder && s.Id > current.Id)))
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>The management list. Includes retired stages so they can be brought back.</summary>
    public async Task<IReadOnlyList<OrderStageRow>> ListAllAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<OrderStage>().AsNoTracking()
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Id)
            .Select(s => new OrderStageRow(
                s.Id,
                s.Name,
                s.Hint,
                s.SortOrder,
                s.IsActive,
                s.WaitersMayAdvance,

                // Orders sitting here right now. Blocks retiring it — the cards would vanish
                // from the board with nowhere to go.
                db.Set<CustomerOrder>().Count(o => o.OrderStageId == s.Id
                    && o.Status != OrderStatus.Completed
                    && o.Status != OrderStatus.Cancelled),

                // Ever held one. Blocks deleting it outright, because completed orders point
                // here and history has to keep resolving.
                db.Set<CustomerOrder>().Any(o => o.OrderStageId == s.Id)))
            .ToListAsync(ct);
    }

    // ---- writes ----

    public async Task<OperationResult> CreateAsync(
        string name, string? hint, bool waitersMayAdvance, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        name = (name ?? "").Trim();

        if (name.Length == 0) return OperationResult.Fail("NameRequired", "Enter a name.");

        await using var db = await factory.CreateDbContextAsync(ct);

        if (await ExistsAsync(db, name, null, ct))
        {
            return OperationResult.Fail("Duplicate", $"There's already a stage called {name}.");
        }

        var last = await db.Set<OrderStage>().MaxAsync(s => (int?)s.SortOrder, ct) ?? -1;

        db.Set<OrderStage>().Add(new OrderStage
        {
            Name = name,
            Hint = string.IsNullOrWhiteSpace(hint) ? null : hint.Trim(),
            SortOrder = last + 1,
            WaitersMayAdvance = waitersMayAdvance,
            CreatedAtUtc = DateTime.UtcNow
        });

        return await SaveAsync(db, ct);
    }

    public async Task<OperationResult> UpdateAsync(
        int id, string name, string? hint, bool waitersMayAdvance, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        name = (name ?? "").Trim();

        if (name.Length == 0) return OperationResult.Fail("NameRequired", "Enter a name.");

        await using var db = await factory.CreateDbContextAsync(ct);

        var stage = await db.Set<OrderStage>().FirstOrDefaultAsync(s => s.Id == id, ct);

        if (stage is null) return OperationResult.Fail("NotFound", "That stage no longer exists.");

        if (await ExistsAsync(db, name, id, ct))
        {
            return OperationResult.Fail("Duplicate", $"There's already a stage called {name}.");
        }

        // Renaming is free and immediate, including for orders already sitting in it. A stage is
        // a label on a column, not a snapshot on a bill — nothing printed depends on it.
        stage.Name = name;
        stage.Hint = string.IsNullOrWhiteSpace(hint) ? null : hint.Trim();
        stage.WaitersMayAdvance = waitersMayAdvance;
        stage.UpdatedAtUtc = DateTime.UtcNow;

        return await SaveAsync(db, ct);
    }

    public async Task<OperationResult> SetActiveAsync(
        int id, bool active, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        await using var db = await factory.CreateDbContextAsync(ct);

        var stage = await db.Set<OrderStage>().FirstOrDefaultAsync(s => s.Id == id, ct);

        if (stage is null) return OperationResult.Fail("NotFound", "That stage no longer exists.");

        if (stage.IsActive == active) return OperationResult.Success;

        if (!active)
        {
            var live = await db.Set<CustomerOrder>().CountAsync(o => o.OrderStageId == id
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled, ct);

            if (live > 0)
            {
                return OperationResult.Fail(
                    "InUse",
                    $"{live} {(live == 1 ? "order is" : "orders are")} in this stage. Move them on first.");
            }

            // An order has to land somewhere when it is punched, and advance to something after.
            var remaining = await db.Set<OrderStage>()
                .CountAsync(s => s.IsActive && s.Id != id, ct);

            if (remaining == 0)
            {
                return OperationResult.Fail(
                    "LastStage", "There has to be at least one stage for orders to go to.");
            }
        }

        stage.IsActive = active;
        stage.UpdatedAtUtc = DateTime.UtcNow;

        return await SaveAsync(db, ct);
    }

    /// <summary>Swaps with its neighbour. Direction is -1 for earlier, 1 for later.</summary>
    public async Task<OperationResult> MoveAsync(int id, int direction, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        await using var db = await factory.CreateDbContextAsync(ct);

        var all = await db.Set<OrderStage>()
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Id)
            .ToListAsync(ct);

        var index = all.FindIndex(s => s.Id == id);
        var target = index + Math.Sign(direction);

        if (index < 0 || target < 0 || target >= all.Count) return OperationResult.Success;

        // Rewritten as a dense 0..n sequence rather than swapping two values, so a list that
        // arrived with duplicate or gapped sort orders comes out clean.
        (all[index], all[target]) = (all[target], all[index]);

        for (var i = 0; i < all.Count; i++)
        {
            all[i].SortOrder = i;
        }

        return await SaveAsync(db, ct);
    }

    /// <summary>
    /// Hard delete, allowed only for a stage no order has ever entered. Anything else has
    /// completed orders pointing at it, and history that cannot resolve its own column name is
    /// worse than a retired stage sitting in a list.
    /// </summary>
    public async Task<OperationResult> DeleteAsync(int id, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        await using var db = await factory.CreateDbContextAsync(ct);

        var stage = await db.Set<OrderStage>().FirstOrDefaultAsync(s => s.Id == id, ct);

        if (stage is null) return OperationResult.Success;

        if (await db.Set<CustomerOrder>().AnyAsync(o => o.OrderStageId == id, ct))
        {
            return OperationResult.Fail(
                "EverUsed", "Orders have been through this stage. Turn it off instead of deleting it.");
        }

        if (stage.IsActive
            && await db.Set<OrderStage>().CountAsync(s => s.IsActive, ct) == 1)
        {
            return OperationResult.Fail(
                "LastStage", "There has to be at least one stage for orders to go to.");
        }

        db.Set<OrderStage>().Remove(stage);

        return await SaveAsync(db, ct);
    }

    // ---- helpers ----

    private async Task<OperationResult> RequireOwnerAsync()
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        return userId is null || !isOwner
            ? OperationResult.Fail("Forbidden", "Only the owner can change the workflow.")
            : OperationResult.Success;
    }

    private static async Task<bool> ExistsAsync(
        AppDbContext db, string name, int? excludeId, CancellationToken ct) =>
        await db.Set<OrderStage>()
            .AnyAsync(s => s.Id != excludeId && EF.Functions.ILike(s.Name, name), ct);

    private async Task<OperationResult> SaveAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return OperationResult.Success;
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Failed to save order stages");
            return OperationResult.Fail("SaveFailed", "Couldn't save that. Refresh and try again.");
        }
    }
}
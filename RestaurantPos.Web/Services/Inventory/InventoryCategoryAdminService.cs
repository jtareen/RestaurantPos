using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Inventory;

/// <summary>
/// All writes to <c>inventory_category</c>. Same policy as <c>expense_category</c>: hard delete
/// while nothing references it, soft delete afterwards.
///
/// Renaming rewrites history by design — items are not snapshotted with their category name, and
/// reports resolve the category through the item's current one. That is deliberate: a category is
/// a filing decision the Owner is allowed to change his mind about, unlike a price.
/// </summary>
public sealed class InventoryCategoryAdminService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    ILogger<InventoryCategoryAdminService> logger)
{
    private const int MaxNameLength = 80;

    private static readonly Dictionary<string, OperationError> Constraints = new()
    {
        ["ux_inventory_category_name"] =
            new OperationError("DuplicateName", "A category with that name already exists.")
    };

    public async Task<(OperationResult Result, int CategoryId)> CreateAsync(
        string name, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return (OwnerOnly, 0);

        var clean = (name ?? "").Trim();

        var invalid = Validate(clean);
        if (invalid is not null) return (invalid, 0);

        await using var db = await factory.CreateDbContextAsync(ct);

        if (await NameTakenAsync(db, clean, excludeId: null, ct)) return (DuplicateName(clean), 0);

        var category = new InventoryCategory
        {
            Name = clean,
            IsActive = true,
            SortOrder = await NextSortOrderAsync(db, ct),
            CreatedAtUtc = DateTime.UtcNow
        };

        db.Set<InventoryCategory>().Add(category);

        var saved = await db.SaveMappedAsync(logger, Constraints, ct);

        return saved.Succeeded
            ? (OperationResult.Success, category.Id)
            : (saved, 0);
    }

    public async Task<OperationResult> UpdateAsync(
        int id, string name, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        var clean = (name ?? "").Trim();

        var invalid = Validate(clean);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.Set<InventoryCategory>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null) return NotFound;

        if (await NameTakenAsync(db, clean, excludeId: id, ct)) return DuplicateName(clean);

        category.Name = clean;
        category.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Hides the category from the item form without touching the items already in it — they keep
    /// it, and the stock screen keeps grouping by it.
    /// </summary>
    public async Task<OperationResult> SetActiveAsync(
        int id, bool active, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.Set<InventoryCategory>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null) return NotFound;
        if (category.IsActive == active) return OperationResult.Success;

        // The item form needs somewhere to put a new ingredient. Hiding the last one would leave
        // "add item" with an empty required field and no way to fix it from that screen.
        if (!active)
        {
            var remaining = await db.Set<InventoryCategory>().AsNoTracking()
                .CountAsync(c => c.IsActive && c.Id != id, ct);

            if (remaining == 0)
            {
                return OperationResult.Fail(
                    "LastCategory", "This is your only category. Add another one before hiding this.");
            }
        }

        category.IsActive = active;
        category.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Hard delete, allowed only while no item references it.
    ///
    /// Counted here rather than letting the FK Restrict throw, so the Owner reads "used by 12
    /// items" instead of a Postgres error code.
    /// </summary>
    public async Task<OperationResult> DeleteAsync(int id, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.Set<InventoryCategory>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null) return OperationResult.Success;   // already gone

        var used = await db.Set<InventoryItem>().AsNoTracking()
            .CountAsync(i => i.InventoryCategoryId == id, ct);

        if (used > 0)
        {
            return OperationResult.Fail(
                "CategoryInUse",
                $"This category holds {used} item{(used == 1 ? "" : "s")}. " +
                "Move them elsewhere, or hide the category instead.");
        }

        var remaining = await db.Set<InventoryCategory>().AsNoTracking().CountAsync(c => c.Id != id, ct);

        if (remaining == 0)
        {
            return OperationResult.Fail(
                "LastCategory", "This is your only category. Add another one before deleting this.");
        }

        db.Set<InventoryCategory>().Remove(category);

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    public async Task<OperationResult> MoveAsync(
        int id, bool up, bool includeInactive, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var all = await db.Set<InventoryCategory>()
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Name)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].SortOrder == i) continue;

            all[i].SortOrder = i;
            all[i].UpdatedAtUtc = now;
        }

        var view = includeInactive ? all : all.Where(c => c.IsActive).ToList();

        var index = view.FindIndex(c => c.Id == id);
        if (index < 0) return NotFound;

        var target = up ? index - 1 : index + 1;

        if (target >= 0 && target < view.Count)
        {
            (view[index].SortOrder, view[target].SortOrder) =
                (view[target].SortOrder, view[index].SortOrder);

            view[index].UpdatedAtUtc = now;
            view[target].UpdatedAtUtc = now;
        }

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    // ---- helpers ----

    private static OperationResult? Validate(string name) =>
        name.Length switch
        {
            0 => OperationResult.Fail("NameRequired", "Enter a name."),
            > MaxNameLength => OperationResult.Fail(
                "NameRequired", $"Name must be {MaxNameLength} characters or fewer."),
            _ => null
        };

    private static async Task<bool> NameTakenAsync(
        AppDbContext db, string name, int? excludeId, CancellationToken ct)
    {
        var lowered = name.ToLower();

        return await db.Set<InventoryCategory>().AsNoTracking()
            .AnyAsync(c => c.Name.ToLower() == lowered && (excludeId == null || c.Id != excludeId), ct);
    }

    private static async Task<int> NextSortOrderAsync(AppDbContext db, CancellationToken ct) =>
        (await db.Set<InventoryCategory>().Select(c => (int?)c.SortOrder).MaxAsync(ct) ?? -1) + 1;

    private static OperationResult NotFound =>
        OperationResult.Fail("NotFound", "That category no longer exists. Refresh the page.");

    private static OperationResult DuplicateName(string name) =>
        OperationResult.Fail("DuplicateName", $"There's already a category called {name}.");

    private static OperationResult OwnerOnly =>
        OperationResult.Fail("Forbidden", "Only the owner can manage categories.");
}
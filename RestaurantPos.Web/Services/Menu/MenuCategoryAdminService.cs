using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Menu;

/// <summary>All writes to <c>menu_category</c>.</summary>
public sealed class MenuCategoryAdminService(
    IDbContextFactory<AppDbContext> factory,
    ILiveOrderProbe liveOrders,
    ILogger<MenuCategoryAdminService> logger)
{
    private const int MaxNameLength = 80;

    private static readonly Dictionary<string, OperationError> Constraints = new()
    {
        ["ux_menu_category_name_eng"] =
            new OperationError("DuplicateCategoryName", "A category with this name already exists.")
    };

    public async Task<OperationResult> CreateAsync(
        string nameEng, string? nameUr, CancellationToken ct = default)
    {
        var name = (nameEng ?? "").Trim();
        var urdu = string.IsNullOrWhiteSpace(nameUr) ? null : nameUr.Trim();

        var invalid = Validate(name, urdu);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var clash = await FindClashAsync(db, name, excludeId: null, ct);
        if (clash is not null) return clash;

        var last = await db.Set<MenuCategory>().Select(c => (int?)c.SortOrder).MaxAsync(ct) ?? -1;

        db.Add(new MenuCategory
        {
            NameEng = name,
            NameUr = urdu,
            IsActive = true,
            SortOrder = last + 1,
            CreatedAtUtc = DateTime.UtcNow
        });

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Categories never freeze. Renaming relabels the group in past reports too, which for a
    /// category is what you want — "Fast Food" becoming "Burgers &amp; Fries" is the same line
    /// of business under a better name.
    /// </summary>
    public async Task<OperationResult> UpdateAsync(
        int id, string nameEng, string? nameUr, CancellationToken ct = default)
    {
        var name = (nameEng ?? "").Trim();
        var urdu = string.IsNullOrWhiteSpace(nameUr) ? null : nameUr.Trim();

        var invalid = Validate(name, urdu);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.Set<MenuCategory>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null) return NotFound;

        var clash = await FindClashAsync(db, name, excludeId: id, ct);
        if (clash is not null) return clash;

        if (category.NameEng == name && category.NameUr == urdu) return OperationResult.Success;

        category.NameEng = name;
        category.NameUr = urdu;
        category.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Soft delete, cascading to the category's items — the same shape as hiding an area, which
    /// takes its tables with it. The UI states the count before calling, so the cascade is
    /// announced rather than silent.
    ///
    /// The item-level gates are checked here for the whole group. Cascading past them would
    /// leave a hidden item sitting inside a live deal, which DealAdminService refuses to build
    /// and DealQueryService will not offer — an inconsistency the database cannot catch.
    /// </summary>
    public async Task<OperationResult> DeactivateAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.Set<MenuCategory>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null) return NotFound;
        if (!category.IsActive) return OperationResult.Success;

        if (await liveOrders.MenuCategoryInLiveOrderAsync(id, ct))
        {
            return OperationResult.Fail(
                "CategoryInLiveOrder",
                "Something from this category is on a live order. Close those bills first.");
        }

        var deals = await db.Set<DealItem>().AsNoTracking()
            .Where(di => di.MenuItemVariant.MenuItem.MenuCategoryId == id
                         && di.MenuItemVariant.MenuItem.IsActive)
            .Select(di => di.Deal.NameEng)
            .Distinct()
            .ToListAsync(ct);

        if (deals.Count > 0)
        {
            return OperationResult.Fail(
                "CategoryInDeal",
                $"Items from this category are used in: {string.Join(", ", deals)}. Remove them from these deals first.");
        }

        var now = DateTime.UtcNow;

        category.IsActive = false;
        category.UpdatedAtUtc = now;

        var items = await db.Set<MenuItem>()
            .Where(i => i.MenuCategoryId == id && i.IsActive)
            .ToListAsync(ct);

        foreach (var item in items)
        {
            item.IsActive = false;
            item.UpdatedAtUtc = now;
        }

        // Variants are untouched throughout. They come back with their items intact.
        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <param name="restoreItems">
    /// Hiding a category hid its items without recording which of them were already hidden, so
    /// bringing them back is a choice the owner makes rather than a side effect.
    /// </param>
    public async Task<OperationResult> ActivateAsync(
        int id, bool restoreItems, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.Set<MenuCategory>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (category is null) return NotFound;
        if (category.IsActive) return OperationResult.Success;

        // Unreachable while ux_menu_category_name_eng stays global — a hidden category still
        // owns its name. Kept for the day that index becomes partial.
        var clash = await FindClashAsync(db, category.NameEng, excludeId: id, ct);
        if (clash is not null) return clash;

        var now = DateTime.UtcNow;

        category.IsActive = true;
        category.UpdatedAtUtc = now;

        if (restoreItems)
        {
            var items = await db.Set<MenuItem>()
                .Where(i => i.MenuCategoryId == id && !i.IsActive)
                .ToListAsync(ct);

            foreach (var item in items)
            {
                item.IsActive = true;
                item.UpdatedAtUtc = now;
            }
        }

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <param name="includeInactive">Must match what the screen is showing, or "move up" skips invisibly.</param>
    public async Task<OperationResult> MoveAsync(
        int id, bool up, bool includeInactive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var all = await db.Set<MenuCategory>()
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.NameEng)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        // Everything created before the first reorder shares sort_order 0, so swapping values
        // only means something after a normalisation pass.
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

    private static OperationResult NotFound =>
        OperationResult.Fail("CategoryNotFound", "That category no longer exists. Refresh the page.");

    private static OperationResult? Validate(string nameEng, string? nameUr)
    {
        if (nameEng.Length == 0)
        {
            return OperationResult.Fail("NameRequired", "Enter a name.");
        }

        if (nameEng.Length > MaxNameLength)
        {
            return OperationResult.Fail("NameRequired", $"Name must be {MaxNameLength} characters or fewer.");
        }

        if (nameUr is { Length: > MaxNameLength })
        {
            return OperationResult.Fail("NameUrTooLong", $"Urdu name must be {MaxNameLength} characters or fewer.");
        }

        return null;
    }

    private static async Task<OperationResult?> FindClashAsync(
        AppDbContext db, string nameEng, int? excludeId, CancellationToken ct)
    {
        var lowered = nameEng.ToLower();

        var clash = await db.Set<MenuCategory>().AsNoTracking()
            .Where(c => (excludeId == null || c.Id != excludeId) && c.NameEng.ToLower() == lowered)
            .Select(c => new { c.NameEng, c.IsActive })
            .FirstOrDefaultAsync(ct);

        if (clash is null) return null;

        return OperationResult.Fail(
            "DuplicateCategoryName",
            $"A category called {clash.NameEng} already exists{(clash.IsActive ? "" : " (currently hidden)")}.");
    }
}
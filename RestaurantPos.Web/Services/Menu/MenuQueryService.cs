using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Web.Services.Menu;

/// <summary>Reads only, for categories, items and variants. Writes live in the admin services.</summary>
public sealed class MenuQueryService(IDbContextFactory<AppDbContext> factory)
{
    public async Task<IReadOnlyList<CategoryRow>> ListCategoriesAsync(
        bool includeInactive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<MenuCategory>().AsNoTracking();

        if (!includeInactive)
        {
            query = query.Where(c => c.IsActive);
        }

        return await query
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.NameEng)
            .Select(c => new CategoryRow(
                c.Id,
                c.NameEng,
                c.NameUr,
                c.IsActive,
                c.SortOrder,
                c.MenuItems.Count(i => i.IsActive),
                c.MenuItems.Count()))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MenuItemRow>> ListItemsAsync(
        int categoryId, string? term, bool includeInactive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<MenuItem>().AsNoTracking().Where(i => i.MenuCategoryId == categoryId);

        if (!includeInactive)
        {
            query = query.Where(i => i.IsActive);
        }

        if (!string.IsNullOrWhiteSpace(term))
        {
            var pattern = $"%{term.Trim()}%";

            // ILike so a pg_trgm index can serve it, and so Urdu names match without a
            // case-folding round trip that would not mean anything for that script anyway.
            query = query.Where(i =>
                EF.Functions.ILike(i.NameEng, pattern) ||
                (i.NameUr != null && EF.Functions.ILike(i.NameUr, pattern)));
        }

        return await query
            .OrderBy(i => i.SortOrder)
            .ThenBy(i => i.NameEng)
            .Select(i => new MenuItemRow(
                i.Id,
                i.MenuCategoryId,
                i.NameEng,
                i.NameUr,
                i.ImagePath,
                i.IsActive,
                i.IsAvailable,
                i.SendsToKitchen,
                i.SortOrder,
                i.Variants.Count(),
                // An item always has a default variant, but the projection cannot assume an
                // invariant the database does not enforce.
                i.Variants.Where(v => v.IsDefault).Select(v => (int?)v.PricePaisa).FirstOrDefault() ?? 0,
                i.Variants.Min(v => (int?)v.PricePaisa) ?? 0,
                i.Variants.Max(v => (int?)v.PricePaisa) ?? 0,
                i.Variants.Count(v => v.IsAvailable),
                i.KitchenStationId,
                i.KitchenStation != null ? i.KitchenStation.Name : null,
                i.Variants
                    .Where(v => v.Code != null)
                    .OrderBy(v => v.SortOrder)
                    .ThenBy(v => v.NameEng)
                    .Select(v => v.Code!)
                    .ToList()))
            .ToListAsync(ct);
    }

    public async Task<MenuItemRow?> GetItemAsync(int itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<MenuItem>().AsNoTracking()
            .Where(i => i.Id == itemId)
            .Select(i => new MenuItemRow(
                i.Id, i.MenuCategoryId, i.NameEng, i.NameUr, i.ImagePath, i.IsActive, i.IsAvailable,
                i.SendsToKitchen,
                i.SortOrder,
                i.Variants.Count(),
                i.Variants.Where(v => v.IsDefault).Select(v => (int?)v.PricePaisa).FirstOrDefault() ?? 0,
                i.Variants.Min(v => (int?)v.PricePaisa) ?? 0,
                i.Variants.Max(v => (int?)v.PricePaisa) ?? 0,
                i.Variants.Count(v => v.IsAvailable),
                i.KitchenStationId,
                i.KitchenStation != null ? i.KitchenStation.Name : null,
                i.Variants
                    .Where(v => v.Code != null)
                    .OrderBy(v => v.SortOrder)
                    .ThenBy(v => v.NameEng)
                    .Select(v => v.Code!)
                    .ToList()))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<VariantRow>> ListVariantsAsync(
        int itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Variants have no is_active — they are hard-deleted — so there is nothing to filter.
        return await db.Set<MenuItemVariant>().AsNoTracking()
            .Where(v => v.MenuItemId == itemId)
            .OrderBy(v => v.SortOrder)
            .ThenBy(v => v.NameEng)
            .Select(v => new VariantRow(
                v.Id,
                v.MenuItemId,
                v.NameEng,
                v.NameUr,
                v.PricePaisa,
                v.IsDefault,
                v.IsAvailable,
                v.SortOrder,
                v.DealItems.Count(),
                v.RecipeLines.Count(),
                // Live, from the moving average each ingredient currently carries. Never stored,
                // so it follows the purchase prices it came from.
                v.RecipeLines.Sum(r => (decimal?)(r.QuantityBase * r.InventoryItem.AvgCostPerBasePaisa)) ?? 0m,
                v.Code))
            .ToListAsync(ct);
    }

    // ---- recipes ----

    /// <summary>
    /// Everything that can go in a recipe. Active ingredients only — a hidden one is something
    /// the Owner has stopped buying, and it has no business appearing in a picker.
    /// </summary>
    public async Task<IReadOnlyList<IngredientOption>> ListIngredientOptionsAsync(
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => i.IsActive)
            .OrderBy(i => i.InventoryCategory.SortOrder)
            .ThenBy(i => i.Name)
            .Select(i => new IngredientOption(
                i.Id,
                i.Name,
                i.InventoryCategory.Name,
                i.BaseUnit,
                i.AvgCostPerBasePaisa))
            .ToListAsync(ct);
    }

    /// <summary>
    /// What one size consumes. Empty is a legitimate answer — recipes are optional, and a
    /// variant with none simply deducts nothing when it sells.
    /// </summary>
    public async Task<IReadOnlyList<RecipeLineRow>> ListRecipeAsync(
        int variantId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<RecipeLine>().AsNoTracking()
            .Where(r => r.MenuItemVariantId == variantId)
            .OrderBy(r => r.InventoryItem.Name)
            .Select(r => new RecipeLineRow(
                r.Id,
                r.InventoryItemId,
                r.InventoryItem.Name,
                r.InventoryItem.BaseUnit,
                r.QuantityBase,
                r.InventoryItem.AvgCostPerBasePaisa))
            .ToListAsync(ct);
    }

    /// <summary>Active categories only — nothing may be filed into a hidden one.</summary>
    public async Task<IReadOnlyList<CategoryRow>> ListCategoryOptionsAsync(
        CancellationToken ct = default) => await ListCategoriesAsync(includeInactive: false, ct);
}
using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Menu;

namespace RestaurantPos.Web.Services.Deals;

/// <summary>Reads only, for deals and their composition.</summary>
public sealed class DealQueryService(IDbContextFactory<AppDbContext> factory)
{
    public async Task<IReadOnlyList<DealRow>> ListAsync(
        string? term, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Deals have no is_active — is_available covers both the nightly 86 and the eleven
        // months a Ramadan deal spends parked — so there is nothing to filter out here.
        var query = db.Set<Deal>().AsNoTracking();

        if (!string.IsNullOrWhiteSpace(term))
        {
            var pattern = $"%{term.Trim()}%";

            query = query.Where(d =>
                EF.Functions.ILike(d.NameEng, pattern) ||
                (d.NameUr != null && EF.Functions.ILike(d.NameUr, pattern)));
        }

        return await query
            .OrderBy(d => d.SortOrder)
            .ThenBy(d => d.NameEng)
            .Select(d => new DealRow(
                d.Id,
                d.NameEng,
                d.NameUr,
                d.Description,
                d.PricePaisa,
                d.ImagePath,
                d.IsAvailable,
                d.SortOrder,
                d.DealItems.Count(),
                d.DealItems.Sum(di => (int?)(di.Quantity * di.MenuItemVariant.PricePaisa)) ?? 0,
                d.Code))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DealComponentRow>> ListComponentsAsync(
        int dealId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<DealItem>().AsNoTracking()
            .Where(di => di.DealId == dealId)
            .OrderBy(di => di.MenuItemVariant.MenuItem.NameEng)
            .ThenBy(di => di.MenuItemVariant.SortOrder)
            .Select(di => new DealComponentRow(
                di.Id,
                di.MenuItemVariantId,
                di.MenuItemVariant.MenuItem.NameEng,
                di.MenuItemVariant.NameEng,
                di.Quantity,
                di.MenuItemVariant.PricePaisa))
            .ToListAsync(ct);
    }

    /// <summary>
    /// What the composition picker can offer. Hidden items and hidden categories are excluded
    /// outright; an item that is merely 86'd tonight is still listed, because parking a deal
    /// component every time a dish runs out would make the picker useless.
    /// </summary>
    public async Task<IReadOnlyList<VariantOption>> ListVariantOptionsAsync(
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<MenuItemVariant>().AsNoTracking()
            .Where(v => v.MenuItem.IsActive && v.MenuItem.MenuCategory.IsActive)
            .OrderBy(v => v.MenuItem.MenuCategory.SortOrder)
            .ThenBy(v => v.MenuItem.NameEng)
            .ThenBy(v => v.SortOrder)
            .Select(v => new VariantOption(
                v.Id,
                v.MenuItem.MenuCategory.NameEng,
                v.MenuItem.NameEng,
                v.NameEng,
                v.PricePaisa))
            .ToListAsync(ct);
    }
}
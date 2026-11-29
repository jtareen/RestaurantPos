using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Web.Services.Media;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Menu;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Deals;

/// <summary>
/// All writes to <c>deal</c> and <c>deal_item</c>. Deals hard-delete for the same reason
/// variants do: they churn, and no report identifies one by id.
/// </summary>
public sealed class DealAdminService(
    IDbContextFactory<AppDbContext> factory,
    ILiveOrderProbe liveOrders,
    ILogger<DealAdminService> logger)
{
    private const int MaxNameLength = 120;
    private const int MaxDescriptionLength = 500;

    private static readonly Dictionary<string, OperationError> Constraints = new()
    {
        ["ux_deal_name_eng"] =
            new OperationError("DuplicateDealName", "A deal with this name already exists."),
        ["ux_deal_item_deal_variant"] =
            new OperationError("DuplicateComponent", "That item is already in this deal. Change its quantity instead."),
        ["ux_deal_code"] = MenuCodeRules.DuplicateError
    };

    public async Task<OperationResult> CreateAsync(
        string nameEng,
        string? nameUr,
        string? description,
        int pricePaisa,
        IReadOnlyCollection<DealComponentDraft> components,
        string? imagePath = null,
        string? code = null,
        CancellationToken ct = default)
    {
        var name = (nameEng ?? "").Trim();
        var urdu = Clean(nameUr);
        var desc = Clean(description);
        var image = Clean(imagePath);
        var cleanCode = MenuCodeRules.Normalize(code);

        var invalid = Validate(name, urdu, desc, pricePaisa, imagePath, image) ?? MenuCodeRules.Validate(cleanCode);
        if (invalid is not null) return invalid;

        var merged = Merge(components);

        if (merged.Count == 0)
        {
            return OperationResult.Fail("NoComponents", "Add at least one item to this deal.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var clash = await FindClashAsync(db, name, excludeId: null, ct);
        if (clash is not null) return clash;

        var codeClash = await MenuCodeRules.FindClashAsync(db, cleanCode, excludeVariantId: null, excludeDealId: null, ct);
        if (codeClash is not null) return codeClash;

        // At creation the components must be things the restaurant is actually selling today.
        var usable = await ValidateVariantsAsync(db, merged.Keys, requireAvailable: true, ct);
        if (usable is not null) return usable;

        var last = await db.Set<Deal>().Select(d => (int?)d.SortOrder).MaxAsync(ct) ?? -1;

        var deal = new Deal
        {
            NameEng = name,
            NameUr = urdu,
            Description = desc,
            PricePaisa = pricePaisa,
            ImagePath = image,
            Code = cleanCode,
            IsAvailable = true,
            SortOrder = last + 1,
            CreatedAtUtc = DateTime.UtcNow
        };

        foreach (var (variantId, quantity) in merged)
        {
            deal.DealItems.Add(new DealItem { MenuItemVariantId = variantId, Quantity = quantity });
        }

        db.Add(deal);

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Fields only — composition goes through <see cref="SetComponentsAsync"/>, which has a gate
    /// this does not need. Price included: past orders snapshot their own.
    /// </summary>
    public async Task<OperationResult> UpdateAsync(
        int id, string nameEng, string? nameUr, string? description, int pricePaisa,
        string? imagePath = null, string? code = null, CancellationToken ct = default)
    {
        var name = (nameEng ?? "").Trim();
        var urdu = Clean(nameUr);
        var desc = Clean(description);
        var image = Clean(imagePath);
        var cleanCode = MenuCodeRules.Normalize(code);

        var invalid = Validate(name, urdu, desc, pricePaisa, imagePath, image) ?? MenuCodeRules.Validate(cleanCode);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var deal = await db.Set<Deal>().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (deal is null) return NotFound;

        var clash = await FindClashAsync(db, name, excludeId: id, ct);
        if (clash is not null) return clash;

        var codeClash = await MenuCodeRules.FindClashAsync(db, cleanCode, excludeVariantId: null, excludeDealId: id, ct);
        if (codeClash is not null) return codeClash;

        deal.Code = cleanCode;

        deal.NameEng = name;
        deal.NameUr = urdu;
        deal.Description = desc;
        deal.PricePaisa = pricePaisa;
        // Reference only — the old file is the sweeper's to remove.
        deal.ImagePath = image;
        deal.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Replaces the whole component list in one write.
    ///
    /// Blocked while the deal sits on a live order: the kitchen ticket already printed with the
    /// old components and the bill is mid-edit. Once those close, composition edits are free —
    /// past orders hold their expanded lines as their own snapshotted rows.
    /// </summary>
    public async Task<OperationResult> SetComponentsAsync(
        int dealId, IReadOnlyCollection<DealComponentDraft> components, CancellationToken ct = default)
    {
        var merged = Merge(components);

        if (merged.Count == 0)
        {
            return OperationResult.Fail("NoComponents", "A deal must contain at least one item.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var deal = await db.Set<Deal>().FirstOrDefaultAsync(d => d.Id == dealId, ct);
        if (deal is null) return NotFound;

        var liveCount = await liveOrders.CountLiveOrdersWithDealAsync(dealId, ct);

        if (liveCount > 0)
        {
            return OperationResult.Fail(
                "DealInLiveOrder",
                $"This deal is on {liveCount} live {(liveCount == 1 ? "order" : "orders")}. Try again after they're closed.");
        }

        // Availability is not required here, unlike at creation: a component that is 86'd
        // tonight should not block fixing a typo in the composition.
        var usable = await ValidateVariantsAsync(db, merged.Keys, requireAvailable: false, ct);
        if (usable is not null) return usable;

        var existing = await db.Set<DealItem>().Where(di => di.DealId == dealId).ToListAsync(ct);

        db.RemoveRange(existing.Where(di => !merged.ContainsKey(di.MenuItemVariantId)));

        foreach (var (variantId, quantity) in merged)
        {
            var row = existing.FirstOrDefault(di => di.MenuItemVariantId == variantId);

            if (row is null)
            {
                db.Add(new DealItem { DealId = dealId, MenuItemVariantId = variantId, Quantity = quantity });
            }
            else if (row.Quantity != quantity)
            {
                row.Quantity = quantity;
            }
        }

        deal.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    public async Task<OperationResult> SetAvailableAsync(
        int id, bool available, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var deal = await db.Set<Deal>().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (deal is null) return NotFound;
        if (deal.IsAvailable == available) return OperationResult.Success;

        deal.IsAvailable = available;
        deal.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Hard delete, one gate. deal_item rows cascade away; order_item.deal_id on historical
    /// lines is SetNull, so a past bill still reprints with everything the kitchen made.
    /// </summary>
    public async Task<OperationResult> DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var deal = await db.Set<Deal>().FirstOrDefaultAsync(d => d.Id == id, ct);
        if (deal is null) return NotFound;

        var liveCount = await liveOrders.CountLiveOrdersWithDealAsync(id, ct);

        if (liveCount > 0)
        {
            return OperationResult.Fail(
                "DealInLiveOrder",
                $"This deal is on {liveCount} live {(liveCount == 1 ? "order" : "orders")}. Close those bills first.");
        }

        db.Remove(deal);

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    public async Task<OperationResult> MoveAsync(int id, bool up, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var all = await db.Set<Deal>()
            .OrderBy(d => d.SortOrder)
            .ThenBy(d => d.NameEng)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].SortOrder == i) continue;

            all[i].SortOrder = i;
            all[i].UpdatedAtUtc = now;
        }

        var index = all.FindIndex(d => d.Id == id);
        if (index < 0) return NotFound;

        var target = up ? index - 1 : index + 1;

        if (target >= 0 && target < all.Count)
        {
            (all[index].SortOrder, all[target].SortOrder) =
                (all[target].SortOrder, all[index].SortOrder);

            all[index].UpdatedAtUtc = now;
            all[target].UpdatedAtUtc = now;
        }

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    // ---- helpers ----

    private static OperationResult NotFound =>
        OperationResult.Fail("DealNotFound", "That deal no longer exists. Refresh the page.");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static OperationResult? Validate(
        string nameEng, string? nameUr, string? description, int pricePaisa,
        string? rawImage, string? image)
    {
        // The key arrives from the browser; only something ImageStorageService produced is
        // allowed to reach image_path.
        if (!string.IsNullOrWhiteSpace(rawImage) && !ImageStorageService.IsValidKey(image))
        {
            return OperationResult.Fail("InvalidImage", "That image reference isn't valid. Upload it again.");
        }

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

        if (description is { Length: > MaxDescriptionLength })
        {
            return OperationResult.Fail(
                "DescriptionTooLong", $"Description must be {MaxDescriptionLength} characters or fewer.");
        }

        if (pricePaisa < 0)
        {
            return OperationResult.Fail("InvalidPrice", "Enter a price of zero or more.");
        }

        return null;
    }

    /// <summary>
    /// One row per variant, quantities summed. ux_deal_item_deal_variant enforces the same
    /// thing, but a duplicate in the picker is a user mistake, not an error worth showing.
    /// </summary>
    private static Dictionary<int, int> Merge(IReadOnlyCollection<DealComponentDraft> components)
    {
        var merged = new Dictionary<int, int>();

        foreach (var component in components)
        {
            if (component.Quantity <= 0) continue;

            merged[component.VariantId] =
                merged.TryGetValue(component.VariantId, out var running)
                    ? running + component.Quantity
                    : component.Quantity;
        }

        return merged;
    }

    private static async Task<OperationResult?> ValidateVariantsAsync(
        AppDbContext db, IEnumerable<int> variantIds, bool requireAvailable, CancellationToken ct)
    {
        var ids = variantIds.ToList();

        var found = await db.Set<MenuItemVariant>().AsNoTracking()
            .Where(v => ids.Contains(v.Id))
            .Select(v => new
            {
                v.Id,
                ItemName = v.MenuItem.NameEng,
                ItemActive = v.MenuItem.IsActive,
                ItemAvailable = v.MenuItem.IsAvailable,
                CategoryActive = v.MenuItem.MenuCategory.IsActive
            })
            .ToListAsync(ct);

        if (found.Count != ids.Count)
        {
            return OperationResult.Fail(
                "ComponentNotFound", "One of those items no longer exists. Reopen this and try again.");
        }

        var hidden = found.FirstOrDefault(v => !v.ItemActive || !v.CategoryActive);

        if (hidden is not null)
        {
            return OperationResult.Fail(
                "ComponentHidden", $"{hidden.ItemName} is no longer on the menu. Remove it from this deal.");
        }

        if (requireAvailable)
        {
            var unavailable = found.FirstOrDefault(v => !v.ItemAvailable);

            if (unavailable is not null)
            {
                return OperationResult.Fail(
                    "ComponentUnavailable",
                    $"{unavailable.ItemName} is marked unavailable. Put it back on the menu first.");
            }
        }

        return null;
    }

    private static async Task<OperationResult?> FindClashAsync(
        AppDbContext db, string nameEng, int? excludeId, CancellationToken ct)
    {
        var lowered = nameEng.ToLower();

        var clash = await db.Set<Deal>().AsNoTracking()
            .Where(d => (excludeId == null || d.Id != excludeId) && d.NameEng.ToLower() == lowered)
            .Select(d => d.NameEng)
            .FirstOrDefaultAsync(ct);

        return clash is null
            ? null
            : OperationResult.Fail("DuplicateDealName", $"A deal called {clash} already exists.");
    }
}
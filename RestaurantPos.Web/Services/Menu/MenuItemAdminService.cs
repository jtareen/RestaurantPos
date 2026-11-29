using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Web.Services.Media;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Menu;

/// <summary>All writes to <c>menu_item</c>, including the invariant the database cannot express:
/// an item always has at least one variant.</summary>
public sealed class MenuItemAdminService(
    IDbContextFactory<AppDbContext> factory,
    ILiveOrderProbe liveOrders,
    ILogger<MenuItemAdminService> logger)
{
    private const int MaxNameLength = 120;
    private const int MaxVariantNameLength = 60;

    /// <summary>Name given to the variant created alongside an item that has only one price.</summary>
    public const string DefaultVariantName = "Regular";

    private static readonly Dictionary<string, OperationError> Constraints = new()
    {
        ["ux_menu_item_category_name"] =
            new OperationError("DuplicateItemName", "This category already has an item with that name."),
        ["ux_variant_item_name"] =
            new OperationError("DuplicateVariantName", "That size name is already used on this item."),
        ["ux_variant_code"] = MenuCodeRules.DuplicateError
    };

    /// <summary>
    /// Creates the item and its first variant in one transaction. An item with no variant has
    /// no price and cannot be ordered, so it is never allowed to exist even briefly.
    /// </summary>
    public async Task<OperationResult> CreateAsync(
        int categoryId,
        string nameEng,
        string? nameUr,
        VariantDraft firstVariant,
        string? imagePath = null,
        IReadOnlyList<RecipeLineDraft>? recipe = null,
        bool sendsToKitchen = true,
        int? kitchenStationId = null,
        CancellationToken ct = default)
    {
        var name = (nameEng ?? "").Trim();
        var urdu = Clean(nameUr);
        var image = CleanImage(imagePath);
        var code = MenuCodeRules.Normalize(firstVariant.Code);

        var invalid = Validate(name, urdu, imagePath, image) ?? MenuCodeRules.Validate(code);
        if (invalid is not null) return invalid;

        var variantName = string.IsNullOrWhiteSpace(firstVariant.NameEng)
            ? DefaultVariantName
            : firstVariant.NameEng.Trim();

        if (variantName.Length > MaxVariantNameLength)
        {
            return OperationResult.Fail(
                "VariantNameRequired", $"Size name must be {MaxVariantNameLength} characters or fewer.");
        }

        if (firstVariant.PricePaisa < 0)
        {
            return OperationResult.Fail("InvalidPrice", "Enter a price of zero or more.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var category = await db.Set<MenuCategory>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == categoryId, ct);

        if (category is null) return CategoryNotFound;
        if (!category.IsActive) return CategoryInactive;

        if (await NameTakenAsync(db, categoryId, name, excludeId: null, ct))
        {
            return DuplicateName(name);
        }

        var kitchen = await ResolveKitchenAsync(db, sendsToKitchen, kitchenStationId, ct);
        if (!kitchen.Result.Succeeded) return kitchen.Result;

        var codeClash = await MenuCodeRules.FindClashAsync(db, code, excludeVariantId: null, excludeDealId: null, ct);
        if (codeClash is not null) return codeClash;

        // Shared with RecipeAdminService so the rules are stated once: positive quantities
        // only, one line per ingredient, and every ingredient still active.
        var prepared = await RecipeAdminService.PrepareAsync(db, recipe ?? [], ct);
        if (!prepared.Result.Succeeded) return prepared.Result;

        var now = DateTime.UtcNow;

        db.Add(new MenuItem
        {
            MenuCategoryId = categoryId,
            NameEng = name,
            NameUr = urdu,
            ImagePath = image,
            IsActive = true,
            IsAvailable = true,
            SendsToKitchen = sendsToKitchen,
            KitchenStationId = kitchen.Id,
            SortOrder = await NextSortOrderAsync(db, categoryId, ct),
            CreatedAtUtc = now,
            Variants =
            {
                new MenuItemVariant
                {
                    NameEng = variantName,
                    NameUr = Clean(firstVariant.NameUr),
                    PricePaisa = firstVariant.PricePaisa,
                    Code = code,
                    // The only variant is necessarily the default.
                    IsDefault = true,
                    IsAvailable = true,
                    SortOrder = 0,
                    CreatedAtUtc = now,
                    // Recipes belong to the size, not the dish. On create there is only one
                    // size, so this is unambiguous; afterwards each size owns its own.
                    RecipeLines = prepared.Lines
                        .Select(l => new RecipeLine
                        {
                            InventoryItemId = l.InventoryItemId,
                            QuantityBase = l.QuantityBase
                        })
                        .ToList()
                }
            }
        });

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Nothing on an item ever freezes, recategorising included: order lines hold
    /// <c>menu_item_id</c> and their own name snapshot, and reports resolve the category
    /// through the item's current one.
    /// </summary>
    public async Task<OperationResult> UpdateAsync(
        int id, int categoryId, string nameEng, string? nameUr, string? imagePath = null,
        bool sendsToKitchen = true,
        int? kitchenStationId = null,
        CancellationToken ct = default)
    {
        var name = (nameEng ?? "").Trim();
        var urdu = Clean(nameUr);
        var image = CleanImage(imagePath);

        var invalid = Validate(name, urdu, imagePath, image);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var kitchen = await ResolveKitchenAsync(db, sendsToKitchen, kitchenStationId, ct);
        if (!kitchen.Result.Succeeded) return kitchen.Result;

        var item = await db.Set<MenuItem>().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return NotFound;

        if (item.MenuCategoryId != categoryId)
        {
            var category = await db.Set<MenuCategory>().AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == categoryId, ct);

            if (category is null) return CategoryNotFound;
            if (!category.IsActive) return CategoryInactive;
        }

        if (await NameTakenAsync(db, categoryId, name, excludeId: id, ct))
        {
            return DuplicateName(name);
        }

        var moved = item.MenuCategoryId != categoryId;

        item.MenuCategoryId = categoryId;
        item.NameEng = name;
        item.NameUr = urdu;
        // Only the reference moves. The previous file is left for MediaCleanupService: the
        // filesystem is not transactional with Postgres, and a delete beside a failed update
        // would leave a live item pointing at nothing.
        item.ImagePath = image;

        // Changed freely, and only forwards: order lines carry their own snapshot of this, so
        // moving a drink to the kitchen next month leaves last week's reprints alone.
        item.SendsToKitchen = sendsToKitchen;
        item.KitchenStationId = kitchen.Id;
        item.UpdatedAtUtc = DateTime.UtcNow;

        // Landing in the middle of another category's ordering would be arbitrary; the end of
        // the list is at least predictable.
        if (moved)
        {
            item.SortOrder = await NextSortOrderAsync(db, categoryId, ct);
        }

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// The daily "khatam ho gaya" toggle. Reversible, loses nothing, and leaves the item in
    /// deals and reports. Never reach for deactivation to do this.
    /// </summary>
    public async Task<OperationResult> SetAvailableAsync(
        int id, bool available, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<MenuItem>().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return NotFound;
        if (item.IsAvailable == available) return OperationResult.Success;

        // Lines already on a live order stay — they were sent to the kitchen. This only stops
        // new additions, which is enforced by the order screen reading is_available.
        item.IsAvailable = available;
        item.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>Soft delete. order_item.menu_item_id is Restrict — this row is the reporting spine.</summary>
    public async Task<OperationResult> DeactivateAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<MenuItem>().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return NotFound;
        if (!item.IsActive) return OperationResult.Success;

        if (await liveOrders.MenuItemInLiveOrderAsync(id, ct))
        {
            return OperationResult.Fail(
                "ItemInLiveOrder", "This item is on a live order. Close that bill first.");
        }

        // Naming the deals is the difference between a useful refusal and a puzzle.
        var deals = await db.Set<DealItem>().AsNoTracking()
            .Where(di => di.MenuItemVariant.MenuItemId == id)
            .Select(di => di.Deal.NameEng)
            .Distinct()
            .ToListAsync(ct);

        if (deals.Count > 0)
        {
            return OperationResult.Fail(
                "ItemInDeal", $"Used in: {string.Join(", ", deals)}. Remove it from these deals first.");
        }

        // Variants are left untouched, not deleted. They come back intact if the item is restored.
        item.IsActive = false;
        item.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    public async Task<OperationResult> ActivateAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<MenuItem>()
            .Include(i => i.MenuCategory)
            .FirstOrDefaultAsync(i => i.Id == id, ct);

        if (item is null) return NotFound;
        if (item.IsActive) return OperationResult.Success;

        if (!item.MenuCategory.IsActive)
        {
            return OperationResult.Fail(
                "CategoryInactive", $"Restore the {item.MenuCategory.NameEng} category first.");
        }

        if (await NameTakenAsync(db, item.MenuCategoryId, item.NameEng, excludeId: id, ct))
        {
            return DuplicateName(item.NameEng);
        }

        item.IsActive = true;
        item.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <param name="includeInactive">Must match what the screen is showing.</param>
    public async Task<OperationResult> MoveAsync(
        int id, bool up, bool includeInactive, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<MenuItem>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return NotFound;

        var all = await db.Set<MenuItem>()
            .Where(i => i.MenuCategoryId == item.MenuCategoryId)
            .OrderBy(i => i.SortOrder)
            .ThenBy(i => i.NameEng)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].SortOrder == i) continue;

            all[i].SortOrder = i;
            all[i].UpdatedAtUtc = now;
        }

        var view = includeInactive ? all : all.Where(i => i.IsActive).ToList();

        var index = view.FindIndex(i => i.Id == id);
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
        OperationResult.Fail("ItemNotFound", "That item no longer exists. Refresh the page.");

    private static OperationResult CategoryNotFound =>
        OperationResult.Fail("CategoryNotFound", "That category no longer exists. Refresh the page.");

    private static OperationResult CategoryInactive =>
        OperationResult.Fail("CategoryInactive", "That category is hidden. Restore it first.");

    private static OperationResult DuplicateName(string name) =>
        OperationResult.Fail("DuplicateItemName", $"This category already has an item called {name}.");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? CleanImage(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : key.Trim();

    private static OperationResult? Validate(
        string nameEng, string? nameUr, string? rawImage, string? image)
    {
        // The key comes from the browser like anything else. Only something this service could
        // have produced is allowed near image_path.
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

        return null;
    }

    private static async Task<bool> NameTakenAsync(
        AppDbContext db, int categoryId, string name, int? excludeId, CancellationToken ct)
    {
        var lowered = name.ToLower();

        return await db.Set<MenuItem>().AsNoTracking()
            .AnyAsync(i => i.MenuCategoryId == categoryId
                           && i.NameEng.ToLower() == lowered
                           && (excludeId == null || i.Id != excludeId), ct);
    }

    /// <summary>
    /// The kitchen to store. A counter item never reaches a kitchen, so it stores none whatever
    /// was sent — the data cannot then say "served at the counter, made on the grill".
    /// </summary>
    private static async Task<(OperationResult Result, int? Id)> ResolveKitchenAsync(
        AppDbContext db, bool sendsToKitchen, int? kitchenStationId, CancellationToken ct)
    {
        if (!sendsToKitchen || kitchenStationId is null) return (OperationResult.Success, null);

        var exists = await db.Set<KitchenStation>().AsNoTracking()
            .AnyAsync(k => k.Id == kitchenStationId, ct);

        return exists
            ? (OperationResult.Success, kitchenStationId)
            : (OperationResult.Fail("KitchenNotFound", "That kitchen no longer exists. Pick another."), null);
    }

    private static async Task<int> NextSortOrderAsync(
        AppDbContext db, int categoryId, CancellationToken ct)
    {
        var last = await db.Set<MenuItem>()
            .Where(i => i.MenuCategoryId == categoryId)
            .Select(i => (int?)i.SortOrder)
            .MaxAsync(ct) ?? -1;

        return last + 1;
    }
}
using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Inventory;

/// <summary>How much of an item should be on hand before an alert fires.</summary>
public sealed record ThresholdDraft(int StorageLocationId, decimal? MinThresholdBase);

/// <summary>
/// All writes to <c>inventory_item</c>, plus the per-location thresholds on
/// <c>inventory_stock</c>.
///
/// One deliberate crossing of a line: <c>StockService</c> owns <c>inventory_stock</c>, but only
/// its <c>quantity_base</c> and <c>allows_negative</c> — the numbers that have to stay in step
/// with the ledger. <c>min_threshold_base</c> is a setting the Owner edits in the item form
/// beside the item-wide reorder level, so it belongs here. Nothing about it can put a balance
/// out of step.
///
/// The rules that freeze: <c>BaseUnit</c> and <c>UnitPreset</c> stop being editable the moment
/// any movement exists, because every stored quantity is expressed in them. Everything else stays
/// editable for life — <c>UnitsPerPurchase</c> included, because it is snapshotted onto every
/// movement and every purchase line as it is used.
/// </summary>
public sealed class InventoryItemAdminService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    ILogger<InventoryItemAdminService> logger)
{
    private const int MaxNameLength = 120;
    private const int MaxUnitLength = 20;

    private static readonly Dictionary<string, OperationError> Constraints = new()
    {
        ["ux_inventory_item_name"] =
            new OperationError("DuplicateName", "An item with that name already exists.")
    };

    /// <summary>
    /// Creates the item and a zero stock row at every active location.
    ///
    /// Opening stock is deliberately not part of this call. Unlike a menu item with no variant —
    /// which has no price and cannot be ordered — an ingredient with no stock is a perfectly
    /// ordinary thing, so the two do not need to be atomic. The form calls
    /// <c>StockService.OpeningAsync</c> per location afterwards, which has its own gate.
    /// </summary>
    public async Task<(OperationResult Result, int ItemId)> CreateAsync(
        int categoryId,
        string name,
        UnitPreset unitPreset,
        string purchaseUnit,
        string baseUnit,
        decimal unitsPerPurchase,
        decimal? reorderThresholdBase = null,
        bool tracksExpiry = false,
        int expiryWarningDays = 7,
        int? preferredSupplierId = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return (OwnerOnly, 0);

        var clean = (name ?? "").Trim();

        var invalid = Validate(clean, purchaseUnit, baseUnit, unitsPerPurchase,
            reorderThresholdBase, expiryWarningDays);

        if (invalid is not null) return (invalid, 0);

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var category = await db.Set<InventoryCategory>().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == categoryId, ct);

        if (category is null) return (CategoryNotFound, 0);
        if (!category.IsActive) return (CategoryInactive, 0);

        if (await NameTakenAsync(db, clean, excludeId: null, ct)) return (DuplicateName(clean), 0);

        var supplierCheck = await ValidateSupplierAsync(db, preferredSupplierId, ct);
        if (supplierCheck is not null) return (supplierCheck, 0);

        var item = new InventoryItem
        {
            InventoryCategoryId = categoryId,
            Name = clean,
            UnitPreset = unitPreset,
            PurchaseUnit = purchaseUnit.Trim(),
            BaseUnit = baseUnit.Trim(),
            UnitsPerPurchase = unitsPerPurchase,
            ReorderThresholdBase = reorderThresholdBase,
            AvgCostPerBasePaisa = 0m,
            TracksExpiry = tracksExpiry,
            ExpiryWarningDays = expiryWarningDays,
            PreferredSupplierId = preferredSupplierId,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.Set<InventoryItem>().Add(item);

        var saved = await db.SaveMappedAsync(logger, Constraints, ct);
        if (!saved.Succeeded) return (saved, 0);

        await StockService.EnsureRowsForItemAsync(db, item.Id, ct);
        await db.SaveChangesAsync(ct);

        await tx.CommitAsync(ct);
        return (OperationResult.Success, item.Id);
    }

    /// <summary>
    /// Everything except the two units, which freeze on the first movement, and the average cost,
    /// which is system-maintained.
    /// </summary>
    public async Task<OperationResult> UpdateAsync(
        int id,
        int categoryId,
        string name,
        string purchaseUnit,
        decimal unitsPerPurchase,
        decimal? reorderThresholdBase = null,
        int expiryWarningDays = 7,
        int? preferredSupplierId = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        var clean = (name ?? "").Trim();

        var invalid = Validate(clean, purchaseUnit, baseUnit: null, unitsPerPurchase,
            reorderThresholdBase, expiryWarningDays);

        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<InventoryItem>().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return NotFound;

        if (item.InventoryCategoryId != categoryId)
        {
            var category = await db.Set<InventoryCategory>().AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == categoryId, ct);

            if (category is null) return CategoryNotFound;
            if (!category.IsActive) return CategoryInactive;
        }

        if (await NameTakenAsync(db, clean, excludeId: id, ct)) return DuplicateName(clean);

        var supplierCheck = await ValidateSupplierAsync(db, preferredSupplierId, ct);
        if (supplierCheck is not null) return supplierCheck;

        item.InventoryCategoryId = categoryId;
        item.Name = clean;
        item.PurchaseUnit = purchaseUnit.Trim();

        // Safe to change: every movement and purchase line snapshots the factor it used, so past
        // conversions stay exactly as they were.
        item.UnitsPerPurchase = unitsPerPurchase;

        item.ReorderThresholdBase = reorderThresholdBase;
        item.ExpiryWarningDays = expiryWarningDays;
        item.PreferredSupplierId = preferredSupplierId;
        item.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Changes the base unit and preset. Only possible while the item has never moved — every
    /// stored quantity is expressed in the base unit, so changing it afterwards would silently
    /// reinterpret the whole ledger.
    /// </summary>
    public async Task<OperationResult> ChangeUnitsAsync(
        int id, UnitPreset unitPreset, string baseUnit, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        if (string.IsNullOrWhiteSpace(baseUnit) || baseUnit.Trim().Length > MaxUnitLength)
        {
            return OperationResult.Fail("BadUnit", $"Enter a base unit of {MaxUnitLength} characters or fewer.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<InventoryItem>().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return NotFound;

        // Nothing to do, and saying so early keeps the gates below from refusing a change that
        // was never being made — the form calls this on every save, not only when it changed.
        if (item.UnitPreset == unitPreset && item.BaseUnit == baseUnit.Trim())
        {
            return OperationResult.Success;
        }

        var moved = await db.Set<StockMovement>().AsNoTracking()
            .AnyAsync(m => m.InventoryItemId == id, ct);

        if (moved)
        {
            return OperationResult.Fail(
                "UnitsLocked",
                $"{item.Name} already has stock history, so its unit can't change. " +
                "Create a new item if the unit is genuinely different.");
        }

        // Recipes lock the unit for the same reason movements do, and it is the more dangerous
        // of the two because nothing would fail loudly.
        //
        // recipe_line.quantity_base is stored in base units. Switch an item from kg → g to
        // kg only and the factor goes 1000 to 1: a line reading 250 stops meaning 250 g and
        // starts meaning 250 kg. Every recipe using it would silently begin deducting a
        // thousand times too much, and the first sign would be a stock count months later.
        var recipes = await db.Set<RecipeLine>().AsNoTracking()
            .Where(r => r.InventoryItemId == id)
            .Select(r => r.MenuItemVariant.MenuItem.NameEng)
            .Distinct()
            .Take(5)
            .ToListAsync(ct);

        if (recipes.Count > 0)
        {
            return OperationResult.Fail(
                "UnitsLocked",
                $"{item.Name} is used in: {string.Join(", ", recipes)}. Its unit can't change " +
                "while a recipe measures in it — the quantities would mean something else.");
        }

        item.UnitPreset = unitPreset;
        item.BaseUnit = baseUnit.Trim();
        item.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Turns batch and expiry tracking on or off.
    ///
    /// On is free: batches start from the next delivery, and stock already on hand is simply
    /// unbatched — it never appears in an expiry list, which is honest, because nobody recorded
    /// when it arrived.
    ///
    /// Off is gated. Existing lots would be stranded holding stock that no screen could show.
    /// </summary>
    public async Task<OperationResult> SetTracksExpiryAsync(
        int id, bool tracks, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<InventoryItem>().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return NotFound;
        if (item.TracksExpiry == tracks) return OperationResult.Success;

        if (!tracks)
        {
            var open = await db.Set<StockMovement>().AsNoTracking()
                .Where(m => m.InventoryItemId == id && m.StockBatchId != null)
                .GroupBy(m => m.StockBatchId!.Value)
                .Select(g => g.Sum(m => m.QuantityBase))
                .Where(remaining => remaining > 0)
                .CountAsync(ct);

            if (open > 0)
            {
                return OperationResult.Fail(
                    "OpenBatches",
                    $"{item.Name} still has {open} batch{(open == 1 ? "" : "es")} with stock in " +
                    "them. Use them up or write them off first.");
            }
        }

        item.TracksExpiry = tracks;
        item.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Per-location low-stock levels, edited inline on the item drawer.
    ///
    /// A null threshold means no alert for that location, which is the default and the right
    /// answer for most rooms — an alert on every item in every room is an alert on nothing.
    /// </summary>
    public async Task<OperationResult> SetThresholdsAsync(
        int id, IReadOnlyList<ThresholdDraft> thresholds, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        if (thresholds.Any(t => t.MinThresholdBase is < 0))
        {
            return OperationResult.Fail("BadThreshold", "A threshold can't be less than zero.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var rows = await db.Set<InventoryStock>()
            .Where(s => s.InventoryItemId == id)
            .ToListAsync(ct);

        if (rows.Count == 0) return NotFound;

        var now = DateTime.UtcNow;

        foreach (var threshold in thresholds)
        {
            var row = rows.FirstOrDefault(s => s.StorageLocationId == threshold.StorageLocationId);
            if (row is null) continue;

            if (row.MinThresholdBase == threshold.MinThresholdBase) continue;

            row.MinThresholdBase = threshold.MinThresholdBase;
            row.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(ct);
        return OperationResult.Success;
    }

    /// <summary>
    /// Soft delete. Restrict from recipes, movements, purchase lines and batches means an item is
    /// never hard-deleted — it is the reporting spine for everything it ever appeared on.
    /// </summary>
    /// <param name="force">
    /// Set once the Owner has confirmed the stock warning. Deactivating with stock on hand leaves
    /// that stock in the valuation, so the dialog offers to write it off first — but the choice
    /// is his, and refusing outright would trap an item he simply stopped buying.
    /// </param>
    public async Task<OperationResult> DeactivateAsync(
        int id, bool force = false, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<InventoryItem>().FirstOrDefaultAsync(i => i.Id == id, ct);
        if (item is null) return NotFound;
        if (!item.IsActive) return OperationResult.Success;

        // Naming the dishes is the difference between a useful refusal and a puzzle.
        var recipes = await db.Set<RecipeLine>().AsNoTracking()
            .Where(r => r.InventoryItemId == id)
            .Select(r => r.MenuItemVariant.MenuItem.NameEng)
            .Distinct()
            .Take(5)
            .ToListAsync(ct);

        if (recipes.Count > 0)
        {
            return OperationResult.Fail(
                "ItemInRecipe",
                $"Used in: {string.Join(", ", recipes)}. Remove it from those recipes first.");
        }

        if (!force)
        {
            var held = await db.Set<InventoryStock>().AsNoTracking()
                .Where(s => s.InventoryItemId == id && s.QuantityBase != 0)
                .SumAsync(s => s.QuantityBase, ct);

            if (held != 0)
            {
                return OperationResult.Fail(
                    "HasStock",
                    $"There's still {held:0.###} {item.BaseUnit} of {item.Name} on hand. " +
                    "Hiding it leaves that in your stock value.");
            }
        }

        item.IsActive = false;
        item.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    public async Task<OperationResult> ActivateAsync(int id, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var item = await db.Set<InventoryItem>()
            .Include(i => i.InventoryCategory)
            .FirstOrDefaultAsync(i => i.Id == id, ct);

        if (item is null) return NotFound;
        if (item.IsActive) return OperationResult.Success;

        if (!item.InventoryCategory.IsActive)
        {
            return OperationResult.Fail(
                "CategoryInactive", $"Restore the {item.InventoryCategory.Name} category first.");
        }

        item.IsActive = true;
        item.UpdatedAtUtc = DateTime.UtcNow;

        // Locations added while this item was hidden have no row for it yet.
        await StockService.EnsureRowsForItemAsync(db, id, ct);

        var saved = await db.SaveMappedAsync(logger, Constraints, ct);
        if (!saved.Succeeded) return saved;

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }

    // ---- helpers ----

    private static OperationResult? Validate(
        string name,
        string purchaseUnit,
        string? baseUnit,
        decimal unitsPerPurchase,
        decimal? reorderThreshold,
        int expiryWarningDays)
    {
        if (name.Length == 0) return OperationResult.Fail("NameRequired", "Enter a name.");

        if (name.Length > MaxNameLength)
        {
            return OperationResult.Fail(
                "NameRequired", $"Name must be {MaxNameLength} characters or fewer.");
        }

        if (string.IsNullOrWhiteSpace(purchaseUnit) || purchaseUnit.Trim().Length > MaxUnitLength)
        {
            return OperationResult.Fail(
                "BadUnit", $"Enter a purchase unit of {MaxUnitLength} characters or fewer.");
        }

        if (baseUnit is not null
            && (string.IsNullOrWhiteSpace(baseUnit) || baseUnit.Trim().Length > MaxUnitLength))
        {
            return OperationResult.Fail(
                "BadUnit", $"Enter a base unit of {MaxUnitLength} characters or fewer.");
        }

        if (unitsPerPurchase <= 0)
        {
            return OperationResult.Fail(
                "BadFactor", "How many base units are in one purchase unit? Enter a number above zero.");
        }

        if (reorderThreshold is < 0)
        {
            return OperationResult.Fail("BadThreshold", "A threshold can't be less than zero.");
        }

        return expiryWarningDays < 0
            ? OperationResult.Fail("BadWarningDays", "Warning days can't be negative.")
            : null;
    }

    private static async Task<OperationResult?> ValidateSupplierAsync(
        AppDbContext db, int? supplierId, CancellationToken ct)
    {
        if (supplierId is null) return null;

        var supplier = await db.Set<Supplier>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == supplierId, ct);

        if (supplier is null)
        {
            return OperationResult.Fail("SupplierNotFound", "That supplier no longer exists.");
        }

        return supplier.IsActive
            ? null
            : OperationResult.Fail("SupplierInactive", $"{supplier.Name} is hidden. Restore them first.");
    }

    private static async Task<bool> NameTakenAsync(
        AppDbContext db, string name, int? excludeId, CancellationToken ct)
    {
        var lowered = name.ToLower();

        return await db.Set<InventoryItem>().AsNoTracking()
            .AnyAsync(i => i.Name.ToLower() == lowered && (excludeId == null || i.Id != excludeId), ct);
    }

    private static OperationResult NotFound =>
        OperationResult.Fail("ItemNotFound", "That item no longer exists. Refresh the page.");

    private static OperationResult CategoryNotFound =>
        OperationResult.Fail("CategoryNotFound", "That category no longer exists. Refresh the page.");

    private static OperationResult CategoryInactive =>
        OperationResult.Fail("CategoryInactive", "That category is hidden. Restore it first.");

    private static OperationResult DuplicateName(string name) =>
        OperationResult.Fail("DuplicateName", $"There's already an item called {name}.");

    private static OperationResult OwnerOnly =>
        OperationResult.Fail("Forbidden", "Only the owner can manage inventory items.");
}
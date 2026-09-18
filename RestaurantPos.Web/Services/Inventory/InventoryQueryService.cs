using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Inventory;

/// <summary>
/// Every read the inventory screens make. No writes, ever.
///
/// Two shapes of query here, and the difference is deliberate. Balances come from
/// <c>inventory_stock</c>, which is the cache and is cheap. Batch remainders come from summing
/// <c>stock_movement</c>, which is the truth and is only read on the two screens that need it —
/// deriving them means there is one number to be wrong about instead of two.
/// </summary>
public sealed class InventoryQueryService(IDbContextFactory<AppDbContext> factory)
{
    // ---- the stock grid ----

    /// <summary>
    /// One row per item, one cell per active location.
    ///
    /// Filtering happens in the database where it can (category, search, hidden) and in memory
    /// where it cannot (the alert views, which depend on per-row computed properties). A
    /// restaurant has hundreds of ingredients, not hundreds of thousands.
    /// </summary>
    public async Task<List<StockGridRow>> StockGridAsync(
        StockGridFilter filter, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var items = db.Set<InventoryItem>().AsNoTracking()
            .Where(i => i.IsActive == (filter.View != StockView.Hidden));

        if (filter.CategoryId is int categoryId)
        {
            items = items.Where(i => i.InventoryCategoryId == categoryId);
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var search = filter.Search.Trim().ToLower();
            items = items.Where(i => i.Name.ToLower().Contains(search));
        }

        var rows = await items
            .OrderBy(i => i.InventoryCategory.SortOrder)
            .ThenBy(i => i.Name)
            .Select(i => new
            {
                i.Id,
                i.Name,
                i.InventoryCategoryId,
                CategoryName = i.InventoryCategory.Name,
                i.BaseUnit,
                i.PurchaseUnit,
                i.UnitsPerPurchase,
                i.AvgCostPerBasePaisa,
                i.ReorderThresholdBase,
                i.TracksExpiry,
                i.IsActive
            })
            .ToListAsync(ct);

        if (rows.Count == 0) return [];

        var itemIds = rows.Select(r => r.Id).ToList();

        var stock = await db.Set<InventoryStock>().AsNoTracking()
            .Where(s => itemIds.Contains(s.InventoryItemId) && s.StorageLocation.IsActive)
            .Where(s => filter.StorageLocationId == null
                        || s.StorageLocationId == filter.StorageLocationId)
            .Select(s => new
            {
                s.InventoryItemId,
                s.StorageLocationId,
                LocationName = s.StorageLocation.Name,
                s.StorageLocation.SortOrder,
                s.QuantityBase,
                s.MinThresholdBase
            })
            .ToListAsync(ct);

        var expiring = await ExpiringItemIdsAsync(db, ct);

        var grid = rows
            .Select(r => new StockGridRow(
                r.Id,
                r.Name,
                r.InventoryCategoryId,
                r.CategoryName,
                r.BaseUnit,
                r.PurchaseUnit,
                r.UnitsPerPurchase,
                r.AvgCostPerBasePaisa,
                r.ReorderThresholdBase,
                r.TracksExpiry,
                expiring.Contains(r.Id),
                r.IsActive,
                stock
                    .Where(s => s.InventoryItemId == r.Id)
                    .OrderBy(s => s.SortOrder)
                    .Select(s => new LocationQuantity(
                        s.StorageLocationId,
                        s.LocationName,
                        s.QuantityBase,
                        s.MinThresholdBase,
                        r.UnitsPerPurchase,
                        r.PurchaseUnit))
                    .ToList()))
            .ToList();

        return filter.View switch
        {
            StockView.NeedsAttention => grid.Where(g => g.NeedsAttention).ToList(),
            StockView.OutOfStock => grid.Where(g => g.IsOutOfStock).ToList(),
            StockView.Expiring => grid.Where(g => g.HasExpiringBatch).ToList(),
            _ => grid
        };
    }

    /// <summary>Active locations, in the order the grid should column them.</summary>
    public async Task<List<StorageLocation>> LocationsAsync(
        bool includeInactive = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<StorageLocation>().AsNoTracking()
            .Where(l => includeInactive || l.IsActive)
            .OrderBy(l => l.SortOrder)
            .ThenBy(l => l.Name)
            .ToListAsync(ct);
    }

    public async Task<List<InventoryCategory>> CategoriesAsync(
        bool includeInactive = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<InventoryCategory>().AsNoTracking()
            .Where(c => includeInactive || c.IsActive)
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Name)
            .ToListAsync(ct);
    }

    // ---- item detail ----

    public async Task<ItemDetail?> ItemAsync(int itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<InventoryItem>().AsNoTracking()
            .Include(i => i.InventoryCategory)
            .Include(i => i.PreferredSupplier)
            .FirstOrDefaultAsync(i => i.Id == itemId, ct);

        if (item is null) return null;

        var locations = await db.Set<InventoryStock>().AsNoTracking()
            .Where(s => s.InventoryItemId == itemId && s.StorageLocation.IsActive)
            .OrderBy(s => s.StorageLocation.SortOrder)
            .Select(s => new LocationQuantity(
                s.StorageLocationId,
                s.StorageLocation.Name,
                s.QuantityBase,
                s.MinThresholdBase,
                item.UnitsPerPurchase,
                item.PurchaseUnit))
            .ToListAsync(ct);

        // The deactivation gate lives here so it is visible before the Owner tries and is
        // refused, not only afterwards.
        var usedIn = await db.Set<RecipeLine>().AsNoTracking()
            .Where(r => r.InventoryItemId == itemId)
            .Select(r => new RecipeUsage(
                r.MenuItemVariant.MenuItemId,
                r.MenuItemVariant.MenuItem.NameEng,
                r.MenuItemVariant.NameEng,
                r.QuantityBase))
            .ToListAsync(ct);

        var lastPurchase = await db.Set<PurchaseLine>().AsNoTracking()
            .Where(l => l.InventoryItemId == itemId && !l.Purchase.IsVoided)
            .OrderByDescending(l => l.Purchase.PurchaseDate)
            .ThenByDescending(l => l.Id)
            .Select(l => new { l.UnitCostPerBasePaisa, l.Purchase.PurchaseDate })
            .FirstOrDefaultAsync(ct);

        return new ItemDetail(
            item.Id,
            item.Name,
            item.InventoryCategoryId,
            item.InventoryCategory.Name,
            item.UnitPreset,
            item.BaseUnit,
            item.PurchaseUnit,
            item.UnitsPerPurchase,
            item.ReorderThresholdBase,
            item.AvgCostPerBasePaisa,
            item.TracksExpiry,
            item.ExpiryWarningDays,
            item.PreferredSupplierId,
            item.PreferredSupplier?.Name,
            item.IsActive,
            locations,
            usedIn,
            lastPurchase is null ? null : (int)decimal.Round(lastPurchase.UnitCostPerBasePaisa, 0),
            lastPurchase?.PurchaseDate);
    }

    // ---- movements ----

    /// <summary>
    /// The ledger, paged and filtered. Read-only without exception: no edit, no delete, no void.
    /// A reversal shows as an ordinary row that points back at what it undid.
    /// </summary>
    public async Task<PagedResult<MovementRow>> MovementsAsync(
        MovementFilter filter,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        bool descending = true,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<StockMovement>().AsNoTracking().AsQueryable();

        if (filter.ItemId is int itemId) query = query.Where(m => m.InventoryItemId == itemId);

        if (filter.StorageLocationId is int locationId)
        {
            query = query.Where(m => m.StorageLocationId == locationId);
        }

        if (filter.MovementType is MovementType type) query = query.Where(m => m.MovementType == type);

        if (filter.From is DateOnly from)
        {
            var fromUtc = from.ToDateTime(TimeOnly.MinValue).ToUniversalTime();
            query = query.Where(m => m.CreatedAtUtc >= fromUtc);
        }

        if (filter.To is DateOnly to)
        {
            var toUtc = to.AddDays(1).ToDateTime(TimeOnly.MinValue).ToUniversalTime();
            query = query.Where(m => m.CreatedAtUtc < toUtc);
        }

        var total = await query.CountAsync(ct);

        // Balance-after is deliberately not sortable. It only means anything in the order the
        // movements happened, so sorting by it would produce a column of numbers that no longer
        // add up to each other.
        query = (sortBy, descending) switch
        {
            ("item", false) => query.OrderBy(m => m.InventoryItem.Name).ThenBy(m => m.Id),
            ("item", true) => query.OrderByDescending(m => m.InventoryItem.Name).ThenByDescending(m => m.Id),
            ("type", false) => query.OrderBy(m => m.MovementType).ThenByDescending(m => m.Id),
            ("type", true) => query.OrderByDescending(m => m.MovementType).ThenByDescending(m => m.Id),
            ("location", false) => query.OrderBy(m => m.StorageLocation.Name).ThenByDescending(m => m.Id),
            ("location", true) => query.OrderByDescending(m => m.StorageLocation.Name).ThenByDescending(m => m.Id),
            ("change", false) => query.OrderBy(m => m.QuantityBase).ThenByDescending(m => m.Id),
            ("change", true) => query.OrderByDescending(m => m.QuantityBase).ThenByDescending(m => m.Id),
            (_, false) => query.OrderBy(m => m.CreatedAtUtc).ThenBy(m => m.Id),
            _ => query.OrderByDescending(m => m.CreatedAtUtc).ThenByDescending(m => m.Id)
        };

        var rows = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(m => new
            {
                m.Id,
                m.CreatedAtUtc,
                m.InventoryItemId,
                ItemName = m.InventoryItem.Name,
                m.MovementType,
                LocationName = m.StorageLocation.Name,
                m.QuantityBase,
                m.BalanceAfterBase,
                m.InventoryItem.UnitsPerPurchase,
                m.InventoryItem.PurchaseUnit,
                m.Reason,
                m.Notes,
                m.ReversesMovementId,

                // The document each movement traces back to, resolved here so the row can just
                // print it. Exactly one of these is ever set, by check constraint.
                PurchaseNo = m.PurchaseLine != null ? m.PurchaseLine.Purchase.PurchaseNo : null,
                ReturnNo = m.PurchaseReturnLine != null
                    ? m.PurchaseReturnLine.PurchaseReturn.ReturnNo
                    : null,
                OrderNum = m.OrderItem != null ? (int?)m.OrderItem.Order.OrderNum : null,
                TransferId = m.StockTransferId,
                ByUserName = db.Users
                    .Where(u => u.Id == m.CreatedByUserId)
                    .Select(u => u.DisplayName)
                    .FirstOrDefault()
            })
            .ToListAsync(ct);

        var mapped = rows
            .Select(r => new MovementRow(
                r.Id,
                r.CreatedAtUtc,
                r.InventoryItemId,
                r.ItemName,
                r.MovementType,
                r.LocationName,
                r.QuantityBase,
                r.BalanceAfterBase,
                r.UnitsPerPurchase,
                r.PurchaseUnit,
                r.Reason,
                r.PurchaseNo
                    ?? r.ReturnNo
                    ?? (r.OrderNum is int num ? $"Order #{num}" : null)
                    ?? (r.TransferId is int id ? $"Transfer #{id}" : null),
                r.Notes,
                r.ByUserName ?? "",
                r.ReversesMovementId))
            .ToList();

        return new PagedResult<MovementRow>(mapped, total);
    }

    // ---- batches and expiry ----

    /// <summary>
    /// Every lot with stock left in it, nearest expiry first.
    ///
    /// Summed from the movement ledger rather than read from a column, which is why this is not
    /// on the stock grid's hot path. Grouped by batch <em>and</em> location, because a lot that
    /// has been split between the store and the kitchen is two rows the Owner has to walk to.
    /// </summary>
    public async Task<List<BatchRow>> BatchesAsync(
        int? itemId = null, bool onlyExpiring = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var today = DateOnly.FromDateTime(DateTime.Now);

        var balances = await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.StockBatchId != null)
            .Where(m => itemId == null || m.InventoryItemId == itemId)
            .GroupBy(m => new { BatchId = m.StockBatchId!.Value, m.StorageLocationId })
            .Select(g => new
            {
                g.Key.BatchId,
                g.Key.StorageLocationId,
                Remaining = g.Sum(m => m.QuantityBase)
            })
            .Where(x => x.Remaining > 0)
            .ToListAsync(ct);

        if (balances.Count == 0) return [];

        var batchIds = balances.Select(b => b.BatchId).Distinct().ToList();
        var locationIds = balances.Select(b => b.StorageLocationId).Distinct().ToList();

        var batches = await db.Set<StockBatch>().AsNoTracking()
            .Where(b => batchIds.Contains(b.Id))
            .Select(b => new
            {
                b.Id,
                b.InventoryItemId,
                b.BatchCode,
                b.ExpiryDate,
                b.ReceivedOn,
                ItemName = b.InventoryItem.Name,
                b.InventoryItem.UnitsPerPurchase,
                b.InventoryItem.PurchaseUnit,
                b.InventoryItem.AvgCostPerBasePaisa,
                b.InventoryItem.ExpiryWarningDays
            })
            .ToDictionaryAsync(b => b.Id, ct);

        var locations = await db.Set<StorageLocation>().AsNoTracking()
            .Where(l => locationIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, l => l.Name, ct);

        var rows = balances
            .Where(b => batches.ContainsKey(b.BatchId))
            .Select(b =>
            {
                var batch = batches[b.BatchId];

                var status = batch.ExpiryDate is null
                    ? ExpiryStatus.NoExpiry
                    : batch.ExpiryDate < today
                        ? ExpiryStatus.Expired
                        : batch.ExpiryDate <= today.AddDays(batch.ExpiryWarningDays)
                            ? ExpiryStatus.ExpiringSoon
                            : ExpiryStatus.Later;

                return new BatchRow(
                    batch.Id,
                    batch.InventoryItemId,
                    batch.ItemName,
                    batch.BatchCode,
                    batch.ExpiryDate,
                    b.StorageLocationId,
                    locations.GetValueOrDefault(b.StorageLocationId, ""),
                    b.Remaining,
                    batch.UnitsPerPurchase,
                    batch.PurchaseUnit,
                    batch.AvgCostPerBasePaisa,
                    status);
            })
            .Where(r => !onlyExpiring || r.Status is ExpiryStatus.Expired or ExpiryStatus.ExpiringSoon)
            // Dated lots first, soonest at the top — the same order FEFO consumes them in.
            .OrderBy(r => r.ExpiryDate.HasValue ? 0 : 1)
            .ThenBy(r => r.ExpiryDate)
            .ThenBy(r => r.ItemName)
            .ToList();

        return rows;
    }

    // ---- transfers ----

    /// <summary>
    /// Transfer history, newest first. Reads the header table rather than the movement ledger,
    /// so one transfer is one row.
    ///
    /// There is no void here and never will be: a wrong transfer is corrected by transferring
    /// back, because the reversal of a transfer is a transfer.
    /// </summary>
    public async Task<PagedResult<TransferRow>> TransfersAsync(
        int? itemId = null,
        int? storageLocationId = null,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        bool descending = true,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<StockTransfer>().AsNoTracking().AsQueryable();

        if (itemId is int id) query = query.Where(t => t.InventoryItemId == id);

        // Either end counts. Filtering to a room should show what came in as well as what left.
        if (storageLocationId is int locationId)
        {
            query = query.Where(t => t.FromStorageLocationId == locationId
                                     || t.ToStorageLocationId == locationId);
        }

        var total = await query.CountAsync(ct);

        // Id is always the tie-break, so a page boundary cannot drop or repeat a row when
        // several transfers share a timestamp.
        query = (sortBy, descending) switch
        {
            ("item", false) => query.OrderBy(t => t.InventoryItem.Name).ThenBy(t => t.Id),
            ("item", true) => query.OrderByDescending(t => t.InventoryItem.Name).ThenByDescending(t => t.Id),
            ("quantity", false) => query.OrderBy(t => t.QuantityBase).ThenByDescending(t => t.Id),
            ("quantity", true) => query.OrderByDescending(t => t.QuantityBase).ThenByDescending(t => t.Id),
            (_, false) => query.OrderBy(t => t.CreatedAtUtc).ThenBy(t => t.Id),
            _ => query.OrderByDescending(t => t.CreatedAtUtc).ThenByDescending(t => t.Id)
        };

        var rows = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(t => new TransferRow(
                t.Id,
                t.CreatedAtUtc,
                t.InventoryItemId,
                t.InventoryItem.Name,
                t.FromStorageLocation.Name,
                t.ToStorageLocation.Name,
                t.QuantityBase,
                t.InventoryItem.UnitsPerPurchase,
                t.InventoryItem.PurchaseUnit,
                t.Notes,
                db.Users.Where(u => u.Id == t.CreatedByUserId)
                    .Select(u => u.DisplayName).FirstOrDefault() ?? ""))
            .ToListAsync(ct);

        return new PagedResult<TransferRow>(rows, total);
    }

    // ---- the overview ----

    /// <summary>
    /// The six numbers on the inventory overview, plus the count of lines the kitchen has seen
    /// but stock has not come out for — which is normally zero and worth showing when it is not.
    /// </summary>
    public async Task<InventorySummary> SummaryAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var today = DateOnly.FromDateTime(DateTime.Now);

        var totals = await db.Set<InventoryStock>().AsNoTracking()
            .Where(s => s.InventoryItem.IsActive && s.StorageLocation.IsActive)
            .GroupBy(s => s.InventoryItemId)
            .Select(g => new
            {
                ItemId = g.Key,
                Total = g.Sum(s => s.QuantityBase),
                LowInARoom = g.Any(s => s.MinThresholdBase != null && s.QuantityBase <= s.MinThresholdBase),
                Short = g.Any(s => s.QuantityBase < 0)
            })
            .ToListAsync(ct);

        var items = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => i.IsActive)
            .Select(i => new { i.Id, i.ReorderThresholdBase, i.AvgCostPerBasePaisa })
            .ToDictionaryAsync(i => i.Id, ct);

        var needsBuying = 0;
        var outOfStock = 0;
        var valuePaisa = 0m;

        foreach (var total in totals)
        {
            if (!items.TryGetValue(total.ItemId, out var item)) continue;

            valuePaisa += total.Total * item.AvgCostPerBasePaisa;

            if (total.Total <= 0) outOfStock++;

            if (total.Total <= 0
                || total.LowInARoom
                || total.Short
                || (item.ReorderThresholdBase is not null && total.Total <= item.ReorderThresholdBase))
            {
                needsBuying++;
            }
        }

        var batches = await BatchesAsync(onlyExpiring: true, ct: ct);

        // Valued at today's average rather than the rate at the time. The exact figure would
        // need a cost snapshot on every movement; this is the right order of magnitude for a
        // "what did I lose this month" card, and the wastage report says so.
        var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

        var wastage = await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.MovementType == MovementType.Wastage && m.CreatedAtUtc >= monthStart)
            .Select(m => -m.QuantityBase * m.InventoryItem.AvgCostPerBasePaisa)
            .SumAsync(ct);

        var pending = await db.Set<OrderItem>().AsNoTracking()
            .CountAsync(l => l.KotPrintedAtUtc != null
                             && l.StockDeductedAtUtc == null
                             && l.LineType != LineType.DealHeader, ct);

        return new InventorySummary(
            needsBuying,
            outOfStock,
            (int)decimal.Round(valuePaisa, 0),
            batches.Count(b => b.Status == ExpiryStatus.ExpiringSoon),
            batches.Count(b => b.Status == ExpiryStatus.Expired),
            (int)decimal.Round(wastage, 0),
            pending);
    }

    /// <summary>
    /// The "needs buying" list on the overview: what is low, with who to buy it from.
    /// Capped, because an Owner who scrolls a dashboard stops opening it.
    /// </summary>
    public async Task<List<StockGridRow>> NeedsBuyingAsync(
        int take = 5, CancellationToken ct = default)
    {
        // The unfiltered grid, then the buying predicate. Reusing StockView.NeedsAttention here
        // swept expiring items into the shopping list — which is also why the "to buy" count,
        // built from low stock alone, never matched the list printed under it.
        var grid = await StockGridAsync(new StockGridFilter(), ct);

        return grid
            .Where(g => g.NeedsBuying)
            .OrderBy(g => g.IsOutOfStock ? 0 : 1)
            .ThenBy(g => g.Name)
            .Take(take)
            .ToList();
    }

    // ---- helpers ----

    /// <summary>
    /// Which items have a lot at or past its warning window. Used to flag the grid without
    /// pulling every batch into it.
    /// </summary>
    private static async Task<HashSet<int>> ExpiringItemIdsAsync(
        AppDbContext db, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);

        var candidates = await db.Set<StockBatch>().AsNoTracking()
            .Where(b => b.ExpiryDate != null
                        && b.InventoryItem.TracksExpiry
                        && b.ExpiryDate <= today.AddDays(b.InventoryItem.ExpiryWarningDays))
            .Select(b => new { b.Id, b.InventoryItemId })
            .ToListAsync(ct);

        if (candidates.Count == 0) return [];

        var ids = candidates.Select(c => c.Id).ToList();

        // Only lots that still hold something. An expired batch already written off is history.
        var live = await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.StockBatchId != null && ids.Contains(m.StockBatchId.Value))
            .GroupBy(m => m.StockBatchId!.Value)
            .Select(g => new { BatchId = g.Key, Remaining = g.Sum(m => m.QuantityBase) })
            .Where(x => x.Remaining > 0)
            .Select(x => x.BatchId)
            .ToListAsync(ct);

        var liveSet = live.ToHashSet();

        return candidates
            .Where(c => liveSet.Contains(c.Id))
            .Select(c => c.InventoryItemId)
            .ToHashSet();
    }
}
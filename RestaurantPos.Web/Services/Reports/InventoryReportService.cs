using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Purchasing;

namespace RestaurantPos.Web.Services.Reports;

/// <summary>
/// The inventory reports. Reads only.
///
/// Separate from <c>InventoryQueryService</c>, which feeds the working screens and is tuned for
/// them — a grid reads the cached balance, a report reads the ledger. Keeping them apart means a
/// report can afford a heavier query without making the stock page slower.
///
/// Every period here is a closed date range on the movement's own timestamp, so a report run
/// twice over the same dates gives the same answer forever.
/// </summary>
public sealed class InventoryReportService(IDbContextFactory<AppDbContext> factory)
{
    // ---- shopping list ----

    /// <summary>
    /// What has fallen to or below the level the Owner set, with who he buys it from and what he
    /// paid last time.
    ///
    /// An item counts if its total is at or below its reorder level, or if any single room is at
    /// or below that room's own level — a full store and an empty kitchen still means someone has
    /// to carry a sack.
    /// </summary>
    public async Task<IReadOnlyList<ShoppingRow>> ShoppingListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var items = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => i.IsActive)
            .Select(i => new
            {
                i.Id,
                i.Name,
                CategoryName = i.InventoryCategory.Name,
                i.UnitsPerPurchase,
                i.PurchaseUnit,
                i.ReorderThresholdBase,
                SupplierName = i.PreferredSupplier != null ? i.PreferredSupplier.Name : null,
                OnHand = i.Stock.Sum(s => (decimal?)s.QuantityBase) ?? 0m,
                LowInARoom = i.Stock.Any(s =>
                    s.MinThresholdBase != null && s.QuantityBase <= s.MinThresholdBase)
            })
            .ToListAsync(ct);

        var wanted = items
            .Where(i => i.OnHand <= 0
                        || i.LowInARoom
                        || (i.ReorderThresholdBase is decimal t && i.OnHand <= t))
            .ToList();

        if (wanted.Count == 0) return [];

        var ids = wanted.Select(i => i.Id).ToList();

        // The last non-voided bill each item appeared on. What he paid then is the number he
        // will argue against in the market.
        var lastBought = await db.Set<PurchaseLine>().AsNoTracking()
            .Where(l => ids.Contains(l.InventoryItemId) && !l.Purchase.IsVoided)
            .GroupBy(l => l.InventoryItemId)
            .Select(g => g
                .OrderByDescending(l => l.Purchase.PurchaseDate)
                .ThenByDescending(l => l.Id)
                .Select(l => new
                {
                    l.InventoryItemId,
                    l.UnitCostPerBasePaisa,
                    l.Purchase.PurchaseDate
                })
                .First())
            .ToDictionaryAsync(x => x.InventoryItemId, ct);

        return wanted
            .Select(i =>
            {
                lastBought.TryGetValue(i.Id, out var last);

                return new ShoppingRow(
                    i.Id, i.Name, i.CategoryName,
                    i.OnHand, i.ReorderThresholdBase,
                    i.UnitsPerPurchase, i.PurchaseUnit,
                    i.SupplierName,
                    last?.UnitCostPerBasePaisa,
                    last?.PurchaseDate);
            })
            // Out of stock first: those stop service, the rest only threaten to.
            .OrderBy(r => r.IsOut ? 0 : 1)
            .ThenBy(r => r.CategoryName)
            .ThenBy(r => r.Name)
            .ToList();
    }

    // ---- valuation ----

    /// <summary>
    /// What is on the shelves right now, valued at each item's moving average.
    ///
    /// A position rather than a period — there is no date range, because "what was my stock worth
    /// last March" would need a ledger replay this system does not keep.
    /// </summary>
    public async Task<IReadOnlyList<ValuationRow>> ValuationAsync(
        int? categoryId = null, int? locationId = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<InventoryStock>().AsNoTracking()
            .Where(s => s.InventoryItem.IsActive && s.StorageLocation.IsActive);

        if (categoryId is int category)
        {
            query = query.Where(s => s.InventoryItem.InventoryCategoryId == category);
        }

        if (locationId is int location)
        {
            query = query.Where(s => s.StorageLocationId == location);
        }

        var rows = await query
            // Empty shelves are not a valuation line. Negatives are.
            .Where(s => s.QuantityBase != 0)
            .Select(s => new ValuationRow(
                s.InventoryItemId,
                s.InventoryItem.Name,
                s.InventoryItem.InventoryCategory.Name,
                s.StorageLocationId,
                s.StorageLocation.Name,
                s.QuantityBase,
                s.InventoryItem.UnitsPerPurchase,
                s.InventoryItem.PurchaseUnit,
                s.InventoryItem.AvgCostPerBasePaisa))
            .ToListAsync(ct);

        return rows
            .OrderBy(r => r.CategoryName)
            .ThenBy(r => r.Name)
            .ThenBy(r => r.LocationName)
            .ToList();
    }

    // ---- wastage ----

    /// <summary>
    /// What was thrown away, by item and reason.
    ///
    /// Valued at each item's average <em>now</em>, not at the rate when it was written off — the
    /// movement carries no cost, and the alternative is no figure at all. The page says so.
    /// </summary>
    public async Task<IReadOnlyList<WastageRow>> WastageAsync(
        DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = Within(db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.MovementType == MovementType.Wastage), from, to);

        var rows = await query
            .GroupBy(m => new
            {
                m.InventoryItemId,
                Name = m.InventoryItem.Name,
                Reason = m.Reason,
                m.InventoryItem.UnitsPerPurchase,
                m.InventoryItem.PurchaseUnit,
                m.InventoryItem.AvgCostPerBasePaisa
            })
            .Select(g => new
            {
                g.Key,
                // Wastage is negative in the ledger, and a reversal is positive, so the sum
                // nets a cancelled write-off back out on its own.
                Quantity = -g.Sum(m => m.QuantityBase)
            })
            .ToListAsync(ct);

        return rows
            .Where(r => r.Quantity > 0)
            .Select(r => new WastageRow(
                r.Key.InventoryItemId,
                r.Key.Name,
                r.Key.Reason ?? StockReason.Other,
                r.Quantity,
                r.Key.UnitsPerPurchase,
                r.Key.PurchaseUnit,
                (int)Math.Round(r.Quantity * r.Key.AvgCostPerBasePaisa, 0)))
            .OrderByDescending(r => r.ValuePaisa)
            .ToList();
    }

    // ---- consumption ----

    /// <summary>
    /// What the kitchen used, from sale deductions.
    ///
    /// Cost comes from what was stamped on each movement, so it is what the stock actually cost
    /// rather than what it would cost to replace. Items whose sales carry no stamped cost still
    /// show their quantity.
    /// </summary>
    public async Task<IReadOnlyList<ConsumptionRow>> ConsumptionAsync(
        DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = Within(db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.MovementType == MovementType.Sale), from, to);

        var rows = await query
            .GroupBy(m => new
            {
                m.InventoryItemId,
                Name = m.InventoryItem.Name,
                CategoryName = m.InventoryItem.InventoryCategory.Name,
                m.InventoryItem.UnitsPerPurchase,
                m.InventoryItem.PurchaseUnit
            })
            .Select(g => new
            {
                g.Key,
                Quantity = -g.Sum(m => m.QuantityBase),
                Cost = g.Sum(m => m.TotalCostPaisa == null
                    ? 0
                    : (m.QuantityBase < 0 ? m.TotalCostPaisa.Value : -m.TotalCostPaisa.Value))
            })
            .ToListAsync(ct);

        return rows
            .Where(r => r.Quantity > 0)
            .Select(r => new ConsumptionRow(
                r.Key.InventoryItemId,
                r.Key.Name,
                r.Key.CategoryName,
                r.Quantity,
                r.Key.UnitsPerPurchase,
                r.Key.PurchaseUnit,
                r.Cost))
            .OrderByDescending(r => r.CostPaisa)
            .ThenBy(r => r.Name)
            .ToList();
    }

    // ---- purchase summary ----

    /// <summary>
    /// What was bought over the period, grouped by supplier or by item.
    ///
    /// By supplier, quantity is left blank: a supplier's sacks, litres and dozens do not add up
    /// to a number that means anything.
    /// </summary>
    public async Task<IReadOnlyList<PurchaseSummaryRow>> PurchaseSummaryAsync(
        PurchaseGrouping grouping,
        DateOnly? from = null,
        DateOnly? to = null,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var lines = db.Set<PurchaseLine>().AsNoTracking()
            .Where(l => !l.Purchase.IsVoided);

        if (from is DateOnly start) lines = lines.Where(l => l.Purchase.PurchaseDate >= start);
        if (to is DateOnly end) lines = lines.Where(l => l.Purchase.PurchaseDate <= end);

        if (grouping == PurchaseGrouping.Supplier)
        {
            var bySupplier = await lines
                .GroupBy(l => l.Purchase.Supplier.Name)
                .Select(g => new
                {
                    Name = g.Key,
                    Bills = g.Select(l => l.PurchaseId).Distinct().Count(),
                    Value = g.Sum(l => l.LineTotalPaisa)
                })
                .ToListAsync(ct);

            return bySupplier
                .Select(s => new PurchaseSummaryRow(s.Name, s.Bills, 0m, 1m, null, s.Value))
                .OrderByDescending(s => s.ValuePaisa)
                .ToList();
        }

        var byItem = await lines
            .GroupBy(l => new
            {
                l.InventoryItemId,
                Name = l.InventoryItem.Name,
                l.InventoryItem.UnitsPerPurchase,
                l.InventoryItem.PurchaseUnit
            })
            .Select(g => new
            {
                g.Key,
                Bills = g.Select(l => l.PurchaseId).Distinct().Count(),
                Quantity = g.Sum(l => l.QuantityBase),
                Value = g.Sum(l => l.LineTotalPaisa)
            })
            .ToListAsync(ct);

        return byItem
            .Select(i => new PurchaseSummaryRow(
                i.Key.Name, i.Bills, i.Quantity,
                i.Key.UnitsPerPurchase, i.Key.PurchaseUnit, i.Value))
            .OrderByDescending(i => i.ValuePaisa)
            .ToList();
    }

    // ---- payables ageing ----

    /// <summary>
    /// Who is owed and how late, straight from the purchasing side. Here so every report is
    /// reachable from one place, rather than duplicated.
    /// </summary>
    public async Task<IReadOnlyList<AgingRow>> PayablesAgingAsync(
        PurchasingQueryService purchasing, CancellationToken ct = default) =>
        await purchasing.PayablesAgingAsync(ct);

    // ---- helpers ----

    /// <summary>
    /// Filters on the movement's own timestamp, inclusive of both days.
    ///
    /// The <c>To</c> bound is the start of the following day rather than its end, so a movement
    /// at 23:59:59.7 is not quietly dropped.
    /// </summary>
    private static IQueryable<StockMovement> Within(
        IQueryable<StockMovement> query, DateOnly? from, DateOnly? to)
    {
        if (from is DateOnly start)
        {
            var fromUtc = start.ToDateTime(TimeOnly.MinValue).ToUniversalTime();
            query = query.Where(m => m.CreatedAtUtc >= fromUtc);
        }

        if (to is DateOnly end)
        {
            var toUtc = end.AddDays(1).ToDateTime(TimeOnly.MinValue).ToUniversalTime();
            query = query.Where(m => m.CreatedAtUtc < toUtc);
        }

        return query;
    }
}
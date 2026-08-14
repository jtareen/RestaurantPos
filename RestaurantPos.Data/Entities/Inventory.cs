using RestaurantPos.Data.Enums;

namespace RestaurantPos.Data.Entities;

/// <summary>
/// An ingredient. Everything is stored in the base unit; purchases are entered in the
/// purchase unit and converted once, on save.
/// </summary>
public class InventoryItem
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    /// <summary>Determines what the UI locks. Immutable once any movement exists.</summary>
    public UnitPreset UnitPreset { get; set; }

    /// <summary>"kg", "dozen", "bori" - what you buy in.</summary>
    public string PurchaseUnit { get; set; } = "";

    /// <summary>"g", "pcs" - what everything is stored in. Immutable once any movement exists.</summary>
    public string BaseUnit { get; set; } = "";

    /// <summary>Base units in one purchase unit. Snapshotted on every movement, so editing is safe.</summary>
    public decimal UnitsPerPurchase { get; set; } = 1m;

    /// <summary>Alert on store + kitchen combined. Null means no reorder alert.</summary>
    public decimal? ReorderThresholdBase { get; set; }

    /// <summary>Alert on kitchen only. Null means no move-to-kitchen alert.</summary>
    public decimal? KitchenThresholdBase { get; set; }

    /// <summary>Moving weighted average, paisa per base unit. Only purchases move this.</summary>
    public decimal AvgCostPerBasePaisa { get; set; }

    /// <summary>Soft delete. Restrict from recipes and movements means it is never hard-deleted.</summary>
    public bool IsActive { get; set; } = true;

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public ICollection<InventoryStock> Stock { get; set; } = new List<InventoryStock>();
    public ICollection<RecipeLine> RecipeLines { get; set; } = new List<RecipeLine>();
}

/// <summary>
/// Current quantity per item per location. A cache of the movement ledger, kept in step
/// transactionally. Both rows are created at 0 when the item is created.
/// </summary>
public class InventoryStock
{
    public int InventoryItemId { get; set; }

    public StockLocation Location { get; set; }

    /// <summary>
    /// Kitchen may go negative - sales are never blocked, and a negative self-corrects when
    /// stock arrives. Store may not: transfers are blocked on insufficient source, so a
    /// negative store balance would be a bug. Enforced by check constraint.
    /// </summary>
    public decimal QuantityBase { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public InventoryItem InventoryItem { get; set; } = null!;
}

/// <summary>
/// The ledger. Append-only: no updates, no deletes, ever. This is the entire purchase,
/// transfer and adjustment history view. Corrections are new adjustment rows.
/// </summary>
public class StockMovement
{
    public int Id { get; set; }

    public int InventoryItemId { get; set; }

    /// <summary>Which balance this row moved.</summary>
    public StockLocation Location { get; set; }

    public MovementType MovementType { get; set; }

    /// <summary>Signed: positive in, negative out. Never zero.</summary>
    public decimal QuantityBase { get; set; }

    /// <summary>What the user actually typed, e.g. 2 (bori).</summary>
    public decimal? QuantityEntered { get; set; }

    /// <summary>Snapshot, so editing the item later never rewrites history.</summary>
    public string? EnteredUnitSnapshot { get; set; }

    /// <summary>Snapshot of the conversion factor used at the time.</summary>
    public decimal? UnitsPerPurchaseSnapshot { get; set; }

    /// <summary>
    /// Running balance at this location after this row. Invariant:
    /// BalanceAfterBase == previous balance + QuantityBase.
    /// </summary>
    public decimal BalanceAfterBase { get; set; }

    /// <summary>Purchases only. Integer paisa.</summary>
    public int? TotalCostPaisa { get; set; }

    /// <summary>Purchases only. TotalCostPaisa / QuantityBase.</summary>
    public decimal? UnitCostPaisa { get; set; }

    /// <summary>Set on both legs of a transfer.</summary>
    public int? StockTransferId { get; set; }

    /// <summary>Set on sale deductions. Traces stock back to the line that consumed it.</summary>
    public int? OrderItemId { get; set; }

    /// <summary>Adjustment reason lives here.</summary>
    public string? Notes { get; set; }

    public string CreatedByUserId { get; set; } = "";

    public DateTime CreatedAtUtc { get; set; }

    public InventoryItem InventoryItem { get; set; } = null!;
    public StockTransfer? StockTransfer { get; set; }
    public OrderItem? OrderItem { get; set; }
}

/// <summary>
/// Transfer header, so history reads as one row per transfer rather than two.
/// One transfer writes this header plus a TransferOut and a TransferIn movement,
/// all in one transaction. Blocked when the source holds less than requested.
/// </summary>
public class StockTransfer
{
    public int Id { get; set; }

    public int InventoryItemId { get; set; }

    public StockLocation FromLocation { get; set; }

    public StockLocation ToLocation { get; set; }

    public decimal QuantityBase { get; set; }

    public decimal? QuantityEntered { get; set; }

    public string? EnteredUnitSnapshot { get; set; }

    public string? Notes { get; set; }

    public string CreatedByUserId { get; set; } = "";

    public DateTime CreatedAtUtc { get; set; }

    public InventoryItem InventoryItem { get; set; } = null!;
    public ICollection<StockMovement> Movements { get; set; } = new List<StockMovement>();
}

/// <summary>
/// What one menu variant consumes. There is no separate Recipe table - the variant is the
/// recipe. Recipes are optional: a variant with no lines deducts nothing.
/// Cost is computed live, never stored.
/// </summary>
public class RecipeLine
{
    public int Id { get; set; }

    public int MenuItemVariantId { get; set; }

    public int InventoryItemId { get; set; }

    /// <summary>In the inventory item's base unit.</summary>
    public decimal QuantityBase { get; set; }

    public MenuItemVariant MenuItemVariant { get; set; } = null!;
    public InventoryItem InventoryItem { get; set; } = null!;
}
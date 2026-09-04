using RestaurantPos.Data.Enums;

namespace RestaurantPos.Data.Entities;

/// <summary>
/// A place stock can sit. Store room, kitchen, cold room, bar.
///
/// Two flags, deliberately separate. <see cref="AllowsNegative"/> says what kind of room this is
/// and effectively never changes; it is the one copied down to <see cref="InventoryStock"/> and
/// locked there by a composite foreign key, because a check constraint is row-local and cannot
/// look up its parent. <see cref="IsSalesPoint"/> says where recipes deduct from and is expected
/// to move as the restaurant reorganises, so it is copied nowhere and changing it is two UPDATEs
/// on this table.
/// </summary>
public class StorageLocation
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    /// <summary>
    /// Structural. A service point (kitchen, bar) may run short; a store room may not.
    /// Copied onto every InventoryStock row for this location and cascaded on update, so
    /// turning a service point back into a store room while it holds a negative balance
    /// fails on the check constraint by itself.
    /// </summary>
    public bool AllowsNegative { get; set; }

    /// <summary>
    /// Recipes deduct here. Exactly one, enforced by a partial unique index.
    /// Only a location with <see cref="AllowsNegative"/> may hold it — sales are never blocked,
    /// so the room they come out of has to be able to go short.
    /// </summary>
    public bool IsSalesPoint { get; set; }

    /// <summary>Pre-selected as the receiving location on a new purchase. Exactly one.</summary>
    public bool IsDefaultReceiving { get; set; }

    /// <summary>Soft delete. Locations are never hard-deleted.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Column order on the stock grid.</summary>
    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public ICollection<InventoryStock> Stock { get; set; } = new List<InventoryStock>();
}

/// <summary>
/// Grouping for the ingredient list. Purely organisational — no cost, no stock.
/// Deliberately unrelated to MenuCategory: "Beverages" on the menu and "Beverages" in the
/// store are different lists that happen to share a word.
/// </summary>
public class InventoryCategory
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    /// <summary>Hard-deletable while unused; soft delete once any item references it.</summary>
    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public ICollection<InventoryItem> Items { get; set; } = new List<InventoryItem>();
}

/// <summary>
/// An ingredient. Everything is stored in the base unit; purchases are entered in the
/// purchase unit and converted once, on save.
/// </summary>
public class InventoryItem
{
    public int Id { get; set; }

    public int InventoryCategoryId { get; set; }

    public string Name { get; set; } = "";

    /// <summary>Determines what the UI locks. Immutable once any movement exists.</summary>
    public UnitPreset UnitPreset { get; set; }

    /// <summary>"kg", "dozen", "bori" - what you buy in.</summary>
    public string PurchaseUnit { get; set; } = "";

    /// <summary>"g", "pcs" - what everything is stored in. Immutable once any movement exists.</summary>
    public string BaseUnit { get; set; } = "";

    /// <summary>Base units in one purchase unit. Snapshotted on every movement, so editing is safe.</summary>
    public decimal UnitsPerPurchase { get; set; } = 1m;

    /// <summary>
    /// Alert on all locations combined. Null means no reorder alert.
    /// The per-location "this room is running low" threshold lives on InventoryStock instead,
    /// because thresholds have to follow locations once locations are dynamic.
    /// </summary>
    public decimal? ReorderThresholdBase { get; set; }

    /// <summary>Moving weighted average, paisa per base unit. Only opening, purchase and purchase return move this.</summary>
    public decimal AvgCostPerBasePaisa { get; set; }

    /// <summary>
    /// Turns on batch tracking. Opt-in, and off by default: most of a restaurant's store —
    /// flour, rice, oil, spices — has no meaningful expiry and batch-tracking it is pure friction.
    /// Can be turned on any time; can only be turned off while no batch holds stock.
    /// </summary>
    public bool TracksExpiry { get; set; }

    /// <summary>
    /// How far ahead the expiry alert fires. Per item rather than a global setting, because
    /// milk wants two days' warning and canned tomatoes want thirty.
    /// </summary>
    public int ExpiryWarningDays { get; set; } = 7;

    /// <summary>Pre-selects the supplier when reordering from a low-stock alert.</summary>
    public int? PreferredSupplierId { get; set; }

    /// <summary>Soft delete. Restrict from recipes, movements and purchase lines means it is never hard-deleted.</summary>
    public bool IsActive { get; set; } = true;

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public InventoryCategory InventoryCategory { get; set; } = null!;
    public Supplier? PreferredSupplier { get; set; }
    public ICollection<InventoryStock> Stock { get; set; } = new List<InventoryStock>();
    public ICollection<RecipeLine> RecipeLines { get; set; } = new List<RecipeLine>();
}

/// <summary>
/// Current quantity per item per location. A cache of the movement ledger, kept in step
/// transactionally. One row exists for every active item at every active location, created
/// at 0, so no read path ever handles a missing row.
/// </summary>
public class InventoryStock
{
    public int InventoryItemId { get; set; }

    public int StorageLocationId { get; set; }

    /// <summary>
    /// Copied from the parent location and held true by a composite foreign key with
    /// ON UPDATE CASCADE. Never written by application code: it arrives on insert from the
    /// location and changes only by cascade. A service that sets it directly is a bug.
    /// </summary>
    public bool AllowsNegative { get; set; }

    /// <summary>
    /// A service point may go negative — sales are never blocked, and a negative self-corrects
    /// when stock arrives. A store room may not: every other write is blocked on insufficient
    /// balance, so a negative there would be a bug. Enforced by check constraint.
    /// </summary>
    public decimal QuantityBase { get; set; }

    /// <summary>
    /// "This room is running low" alert. Null means no alert for this location.
    /// Replaces the fixed KitchenThresholdBase from Phase 1.
    /// </summary>
    public decimal? MinThresholdBase { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public InventoryItem InventoryItem { get; set; } = null!;
    public StorageLocation StorageLocation { get; set; } = null!;
}

/// <summary>
/// A received lot of an expiry-tracked item. Created only for items with TracksExpiry.
///
/// Deliberately carries no quantity column: a batch's remaining quantity at a location is a
/// SUM over StockMovement. Deriving it means there is one number to be wrong about instead of
/// two, and batch balances are only read on the expiry screen and during FEFO selection.
/// </summary>
public class StockBatch
{
    public int Id { get; set; }

    public int InventoryItemId { get; set; }

    /// <summary>Null for opening stock and positive adjustments.</summary>
    public int? PurchaseLineId { get; set; }

    /// <summary>The supplier's own lot code. Free text.</summary>
    public string? BatchCode { get; set; }

    public DateOnly? ExpiryDate { get; set; }

    /// <summary>Drives the FEFO tie-break when two batches share an expiry date.</summary>
    public DateOnly ReceivedOn { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public InventoryItem InventoryItem { get; set; } = null!;
    public PurchaseLine? PurchaseLine { get; set; }
}

/// <summary>
/// The stock ledger. Append-only: no updates, no deletes, ever. Corrections are new rows.
///
/// Undoing something writes a reversal: same movement type, opposite sign,
/// <see cref="ReversesMovementId"/> set. The sign check waives itself for those rows, and the
/// unique index means a movement can be reversed once. Same shape as
/// <see cref="SupplierLedgerEntry.ReversesEntryId"/>, deliberately.
/// </summary>
public class StockMovement
{
    public int Id { get; set; }

    public int InventoryItemId { get; set; }

    /// <summary>Which balance this row moved.</summary>
    public int StorageLocationId { get; set; }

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
    /// BalanceAfterBase == previous balance at this location + QuantityBase.
    /// </summary>
    public decimal BalanceAfterBase { get; set; }

    /// <summary>Opening, purchase and purchase return only. Integer paisa.</summary>
    public int? TotalCostPaisa { get; set; }

    /// <summary>Opening, purchase and purchase return only. TotalCostPaisa / QuantityBase.</summary>
    public decimal? UnitCostPaisa { get; set; }

    /// <summary>
    /// Set for expiry-tracked items. Null on an unbatched consumption — which happens only at
    /// a service point running negative, where there is no batch left to take from.
    /// </summary>
    public int? StockBatchId { get; set; }

    /// <summary>Set on both legs of a transfer.</summary>
    public int? StockTransferId { get; set; }

    /// <summary>Set on sale deductions. Traces stock back to the line that consumed it.</summary>
    public int? OrderItemId { get; set; }

    /// <summary>Set on purchase movements. Traces stock back to the bill that brought it in.</summary>
    public int? PurchaseLineId { get; set; }

    /// <summary>Set on purchase return movements.</summary>
    public int? PurchaseReturnLineId { get; set; }

    /// <summary>Required on wastage, optional on adjustment, null everywhere else.</summary>
    public StockReason? Reason { get; set; }

    /// <summary>Set on reversal rows only. Points at the movement being undone.</summary>
    public int? ReversesMovementId { get; set; }

    public string? Notes { get; set; }

    public string CreatedByUserId { get; set; } = "";

    public DateTime CreatedAtUtc { get; set; }

    public InventoryItem InventoryItem { get; set; } = null!;
    public StorageLocation StorageLocation { get; set; } = null!;
    public StockBatch? StockBatch { get; set; }
    public StockTransfer? StockTransfer { get; set; }
    public OrderItem? OrderItem { get; set; }
    public PurchaseLine? PurchaseLine { get; set; }
    public PurchaseReturnLine? PurchaseReturnLine { get; set; }
    public StockMovement? ReversesMovement { get; set; }
}

/// <summary>
/// Transfer header, so history reads as one row per transfer rather than two.
/// One transfer writes this header plus a TransferOut and a TransferIn movement,
/// all in one transaction. Blocked when the source holds less than requested — including
/// out of a service point, because transfers happen between rushes and there is always
/// time to count first.
///
/// There is no transfer void. A wrong transfer is corrected by transferring back, because
/// the reversal of a transfer is a transfer, and a second mechanism would only create a case
/// where the two disagree.
/// </summary>
public class StockTransfer
{
    public int Id { get; set; }

    public int InventoryItemId { get; set; }

    public int FromStorageLocationId { get; set; }

    public int ToStorageLocationId { get; set; }

    public decimal QuantityBase { get; set; }

    public decimal? QuantityEntered { get; set; }

    public string? EnteredUnitSnapshot { get; set; }

    public string? Notes { get; set; }

    public string CreatedByUserId { get; set; } = "";

    public DateTime CreatedAtUtc { get; set; }

    public InventoryItem InventoryItem { get; set; } = null!;
    public StorageLocation FromStorageLocation { get; set; } = null!;
    public StorageLocation ToStorageLocation { get; set; } = null!;
    public ICollection<StockMovement> Movements { get; set; } = new List<StockMovement>();
}

/// <summary>
/// What one menu variant consumes. There is no separate Recipe table - the variant is the
/// recipe. Recipes are optional: a variant with no lines deducts nothing.
/// Cost is computed live, never stored.
///
/// Unchanged from Phase 1. The only difference is that deduction resolves its location from
/// StorageLocation.IsSalesPoint instead of a hard-coded kitchen.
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
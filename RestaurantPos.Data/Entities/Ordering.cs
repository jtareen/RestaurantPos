using RestaurantPos.Data.Enums;

namespace RestaurantPos.Data.Entities;

/// <summary>
/// Single-row configuration. Seeded at installation, so no code path handles a missing row.
/// Charge settings are snapshotted onto each order; identity fields are not.
/// </summary>
public class RestaurantSettings
{
    /// <summary>Always 1. Enforced by a check constraint.</summary>
    public int Id { get; set; } = 1;

    // --- Identity (receipt header). Not snapshotted - reprints show current details. ---

    public string RestaurantName { get; set; } = "";
    public string? Address { get; set; }
    public string? Phone { get; set; }

    /// <summary>Relative path to the source image. Rasterise to monochrome at print time.</summary>
    public string? LogoPath { get; set; }

    // --- Service charge ---

    public ChargeType ServiceChargeType { get; set; } = ChargeType.None;

    /// <summary>Set only when ServiceChargeType is Percent.</summary>
    public decimal? ServiceChargeRate { get; set; }

    /// <summary>Set only when ServiceChargeType is Amount.</summary>
    public int? ServiceChargeAmountPaisa { get; set; }

    // --- Tax ---

    public ChargeType TaxType { get; set; } = ChargeType.None;

    public decimal? TaxRate { get; set; }

    public int? TaxAmountPaisa { get; set; }

    // --- Purchase tax. A different tax from the one above: this is what the restaurant pays
    //     its suppliers, not what it charges its customers. Off by default, because most
    //     restaurants here do not track input tax at all. ---

    /// <summary>
    /// Shows or hides the tax row on the purchase form. When false, every purchase is written
    /// with TaxType = None and the Owner never sees the field.
    /// </summary>
    public bool PurchaseTaxEnabled { get; set; }

    /// <summary>Pre-fills the rate on a new purchase. Set only when PurchaseTaxEnabled.</summary>
    public decimal? PurchaseTaxRate { get; set; }

    /// <summary>
    /// Pre-fills the mode on a new purchase. Set only when PurchaseTaxEnabled.
    /// Exclusive: supplier rates are net and the tax is added on top.
    /// Inclusive: supplier rates already contain the tax.
    /// </summary>
    public TaxMode? PurchaseTaxMode { get; set; }

    // --- Staff sign-in ---

    /// <summary>
    /// When false, PIN sign-in is refused and signed-in waiters are signed out. Waiter accounts
    /// are untouched. On by default, so an update changes nothing until the owner turns it off.
    /// </summary>
    public bool WaitersCanSignIn { get; set; } = true;

    /// <summary>
    /// When true, sending a new order to the kitchen from the till asks which waiter is serving
    /// it, and that waiter's name prints on the KOT and bill. Independent of
    /// <see cref="WaitersCanSignIn"/>: a restaurant whose waiters have no phones can still assign
    /// them. Off by default, so an update changes nothing until the owner turns it on.
    /// </summary>
    public bool AssignWaiterToOrders { get; set; }

    /// <summary>
    /// When true, the waiter picker offers only the waiters assigned to the order's table, or to
    /// its area when the table has none of its own. Only has an effect while
    /// <see cref="AssignWaiterToOrders"/> is on and <see cref="ServiceMode"/> is Tables. Off by
    /// default, so an update changes nothing until the owner turns it on.
    /// </summary>
    public bool ShowOnlyTableWaiters { get; set; }

    // --- Payment ---

    /// <summary>
    /// Whether taking payment prints the final receipt. Always by default, so an update changes
    /// nothing until the owner picks otherwise.
    /// </summary>
    public ReceiptPrintMode ReceiptPrintMode { get; set; } = ReceiptPrintMode.Always;

    // --- Service ---

    /// <summary>
    /// Whether the till starts on the table picker or straight on the menu. Tables by default, so
    /// an update changes nothing until the owner picks Counter.
    /// </summary>
    public ServiceMode ServiceMode { get; set; } = ServiceMode.Tables;

    public DateTime? UpdatedAtUtc { get; set; }
}

/// <summary>
/// A trading session, not a calendar day. Exactly one is open at any moment - one UI button
/// closes the current day and opens the next in a single transaction.
/// </summary>
public class BusinessDay
{
    public int Id { get; set; }

    /// <summary>Local date of OpenedAtUtc. Display and grouping label only - NOT unique.</summary>
    public DateOnly BusinessDate { get; set; }

    public DateTime OpenedAtUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }

    public BusinessDayStatus Status { get; set; } = BusinessDayStatus.Open;

    public string OpenedByUserId { get; set; } = "";
    public string? ClosedByUserId { get; set; }

    /// <summary>
    /// Order numbering counter. Incremented with UPDATE ... RETURNING to take a row lock;
    /// never MAX(order_num) + 1, which races between two tablets.
    /// </summary>
    public int NextOrderNum { get; set; } = 1;

    public ICollection<CustomerOrder> Orders { get; set; } = new List<CustomerOrder>();
}

/// <summary>
/// Named "CustomerOrder" because ORDER is a reserved SQL keyword.
/// </summary>
public class CustomerOrder
{
    public int Id { get; set; }

    public int BusinessDayId { get; set; }

    /// <summary>Sequential within the business day, resetting to 1 each day.</summary>
    public int OrderNum { get; set; }

    public OrderType OrderType { get; set; }

    public OrderStatus Status { get; set; } = OrderStatus.Pending;

    /// <summary>
    /// Which workflow step it is sitting in. Null while pending — the order has not been punched,
    /// so it is not in the workflow yet — and kept afterwards, including once completed, so
    /// history can still say which column a bill was in when it was paid.
    ///
    /// Restrict on delete: a stage that has ever held an order can only be retired, never
    /// removed.
    /// </summary>
    public int? OrderStageId { get; set; }

    // --- Placement. Both mutable: an order can be moved between tables and areas. ---

    /// <summary>
    /// Required for dine-in in Tables mode, null for take-away. Null on a counter-mode dine-in
    /// order too, which has no table or area at all.
    /// </summary>
    public int? AreaId { get; set; }

    /// <summary>Null for area-level overflow orders and all take-away.</summary>
    public int? DiningTableId { get; set; }

    /// <summary>Not "WaiterId" - owners take orders too, and take-away is usually counter staff.</summary>
    public string TakenByUserId { get; set; } = "";

    /// <summary>
    /// The waiter serving the order, which is not always who typed it in: at the till the owner
    /// or a manager punches orders for a waiter's table. Null means the counter, or that waiter
    /// assignment was off when the order was sent. Only ever written while
    /// RestaurantSettings.AssignWaiterToOrders is on.
    /// </summary>
    public string? AssignedWaiterUserId { get; set; }

    // --- Money. All integer paisa. Computed by the shared money helper, never inline. ---

    public int SubtotalPaisa { get; set; }

    public ChargeType DiscountType { get; set; } = ChargeType.None;
    public decimal? DiscountRate { get; set; }
    public int DiscountPaisa { get; set; }

    /// <summary>Snapshotted from RestaurantSettings at creation.</summary>
    public ChargeType ServiceChargeType { get; set; } = ChargeType.None;
    public decimal? ServiceChargeRate { get; set; }
    public int ServiceChargePaisa { get; set; }

    /// <summary>Snapshotted from RestaurantSettings at creation.</summary>
    public ChargeType TaxType { get; set; } = ChargeType.None;
    public decimal? TaxRate { get; set; }
    public int TaxPaisa { get; set; }

    /// <summary>Always 0-99. The total is always rounded up to the next whole rupee.</summary>
    public int RoundingAdjustmentPaisa { get; set; }

    /// <summary>Always a multiple of 100.</summary>
    public int TotalPaisa { get; set; }

    public string? Notes { get; set; }

    // --- Lifecycle timestamps ---

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ConfirmedAtUtc { get; set; }

    /// <summary>
    /// When the order entered the stage it is in now. Replaces the old ready_at / served_at
    /// pair, which named two specific steps and so could not survive those steps becoming the
    /// owner's to define.
    ///
    /// One column rather than a history table: the board needs "how long has this been sitting
    /// here", and nothing has ever needed the full trail.
    /// </summary>
    public DateTime? StageEnteredAtUtc { get; set; }

    public DateTime? CompletedAtUtc { get; set; }

    // --- Cancellation: no money ever changed hands ---

    public DateTime? CancelledAtUtc { get; set; }
    public string? CancelledByUserId { get; set; }

    /// <summary>Optional. UI offers tappable chips plus free text.</summary>
    public string? CancelReason { get; set; }

    // --- Restore from the recycle bin. The cancel stamps above must be cleared on a live order
    //     (ck_order_cancelled_shape), so they are copied here first; otherwise restoring would
    //     erase the only record that the order was ever cancelled. Only the latest
    //     cancel/restore pair is kept. ---

    public DateTime? RestoredAtUtc { get; set; }
    public string? RestoredByUserId { get; set; }
    public DateTime? RestoredCancelledAtUtc { get; set; }
    public string? RestoredCancelledByUserId { get; set; }
    public string? RestoredCancelReason { get; set; }

    // --- Void: money changed hands and is being reversed. Completed orders only. ---

    public bool IsVoided { get; set; }
    public DateTime? VoidedAtUtc { get; set; }
    public string? VoidedByUserId { get; set; }

    /// <summary>
    /// The day the reversal happened, which may differ from BusinessDayId.
    /// Audit field only - it never enters a net sales calculation.
    /// </summary>
    public int? VoidedBusinessDayId { get; set; }

    public string? VoidReason { get; set; }

    public BusinessDay BusinessDay { get; set; } = null!;
    public OrderStage? OrderStage { get; set; }
    public Area? Area { get; set; }
    public DiningTable? DiningTable { get; set; }
    public ICollection<OrderItem> Items { get; set; } = new List<OrderItem>();
}

/// <summary>
/// The ledger row. Everything needed to reprint a bill, print a kitchen ticket, or run a
/// report lives here - never read from the catalog at print time.
/// </summary>
public class OrderItem
{
    public int Id { get; set; }

    public int OrderId { get; set; }

    /// <summary>Print order: the waiter's entry sequence, not id order.</summary>
    public int LineNo { get; set; }

    public LineType LineType { get; set; } = LineType.Item;

    /// <summary>Set on DealComponent rows only, pointing at the DealHeader.</summary>
    public int? ParentOrderItemId { get; set; }

    // --- Catalog links ---

    /// <summary>Reporting spine. Restrict, and menu items only ever soft-delete. Null on DealHeader.</summary>
    public int? MenuItemId { get; set; }

    /// <summary>Drill-down only. SetNull - goes null if the variant is later hard-deleted.</summary>
    public int? MenuItemVariantId { get; set; }

    /// <summary>Set on DealHeader rows. SetNull - deals are hard-deletable.</summary>
    public int? DealId { get; set; }

    // --- Snapshots. Immutable once written. ---

    public string? ItemNameSnapshot { get; set; }

    /// <summary>Urdu receipts rasterise from this, so reprints match what originally printed.</summary>
    public string? ItemNameUrSnapshot { get; set; }

    public string? VariantNameSnapshot { get; set; }

    /// <summary>Set on DealHeader rows only.</summary>
    public string? DealNameSnapshot { get; set; }

    /// <summary>Set on DealHeader rows only. Urdu bills rasterise from this.</summary>
    public string? DealNameUrSnapshot { get; set; }

    /// <summary>Kept out of the shaped Urdu run when null — the English variant prints beside it.</summary>
    public string? VariantNameUrSnapshot { get; set; }

    /// <summary>
    /// Whether this line belongs on the kitchen ticket. Snapshotted like every other field here:
    /// moving a drink to kitchen-made next month must not change what a bill reprinted from last
    /// week says was sent where.
    ///
    /// False on a deal header, which carries no food of its own — its components each answer for
    /// themselves.
    /// </summary>
    public bool SendsToKitchen { get; set; } = true;

    public int Quantity { get; set; }

    /// <summary>The money. Always 0 on DealComponent rows.</summary>
    public int UnitPricePaisa { get; set; }

    /// <summary>Equals UnitPricePaisa * Quantity.</summary>
    public int TotalPricePaisa { get; set; }

    /// <summary>"no chillies", "extra spicy". Prints on the KOT.</summary>
    public string? Notes { get; set; }

    // --- Kitchen ticket ---

    /// <summary>Null means the kitchen has not seen this line yet.</summary>
    public DateTime? KotPrintedAtUtc { get; set; }

    /// <summary>1, 2, 3... per order. Set together with KotPrintedAtUtc.</summary>
    public int? KotBatchNo { get; set; }

    // --- Void. Only printed lines are voided; unprinted lines are hard-deleted. ---

    /// <summary>The whole line is off the bill. Distinct from a partial cancel.</summary>
    public bool IsVoided { get; set; }

    /// <summary>
    /// How many of this line have been cancelled while the rest still stands — "make it 4 rotis
    /// instead of 5". Always strictly less than <see cref="Quantity"/>: cancelling all of them
    /// is <see cref="IsVoided"/> instead, so there is exactly one way to express a dead line.
    ///
    /// <see cref="Quantity"/> stays as ordered. It is what the kitchen was told to make and what
    /// stock was deducted for; the customer simply is not charged for all of it.
    /// </summary>
    public int VoidedQuantity { get; set; }
    public DateTime? VoidedAtUtc { get; set; }
    public string? VoidedByUserId { get; set; }
    public string? VoidReason { get; set; }

    /// <summary>
    /// Idempotency guard for inventory deduction. Without it a second KOT batch or a
    /// crash retry double-deducts.
    /// </summary>
    public DateTime? StockDeductedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public CustomerOrder Order { get; set; } = null!;
    public OrderItem? Parent { get; set; }
    public ICollection<OrderItem> Components { get; set; } = new List<OrderItem>();
    public MenuItem? MenuItem { get; set; }
    public MenuItemVariant? MenuItemVariant { get; set; }
    public Deal? Deal { get; set; }
}
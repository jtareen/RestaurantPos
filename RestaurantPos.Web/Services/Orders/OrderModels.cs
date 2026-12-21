using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Components.Common;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// One order on the live board or the waiter's list. Everything a card needs and nothing more —
/// the lines are loaded only when a card is expanded.
/// </summary>
public sealed record LiveOrderRow(
    int Id,
    int OrderNum,
    OrderStatus Status,
    int? OrderStageId,
    string? StageName,
    OrderType OrderType,
    int? AreaId,
    string? AreaName,
    int? TableId,
    string? TableCode,
    string TakenByUserId,
    string TakenByName,
    int LineCount,
    int TotalPaisa,
    DateTime CreatedAtUtc,
    DateTime? ConfirmedAtUtc,
    int UnprintedLineCount,
    int UnprintedKitchenLineCount,
    string? AssignedWaiterUserId = null,
    string? WaiterName = null)
{
    /// <summary>
    /// The "modified" indicator, derived rather than stored. An order past confirmation that
    /// still holds a line the kitchen has never seen is exactly an order someone has added to.
    /// No column, no state churn, and the board can never disagree with what is actually cooking.
    /// </summary>
    public bool HasNewItems => UnprintedLineCount > 0 && Status != OrderStatus.Pending;

    /// <summary>
    /// Whether pressing the new-items button will actually produce paper. False when everything
    /// waiting is a counter item, which is what makes the button say Confirm instead of Print.
    /// </summary>
    public bool HasKitchenNewItems => UnprintedKitchenLineCount > 0;

    /// <summary>
    /// What the board's column heading says for this order. Pending has no stage of its own —
    /// it is not in the workflow yet — so it keeps a fixed label.
    /// </summary>
    public string StatusLabel => Status switch
    {
        OrderStatus.Pending => "Pending",
        OrderStatus.Completed => "Paid",
        OrderStatus.Cancelled => "Cancelled",
        _ => StageName ?? "In progress"
    };

    /// <summary>"G1", "Garden", or "Take-away" — whatever identifies this order at a glance.</summary>
    public string PlacementLabel =>
        OrderType == OrderType.TakeAway
            ? "Take-away"
            : TableCode ?? AreaName ?? "Dine-in";

    public string TotalText => Money.Format(TotalPaisa);
}

/// <summary>One line as it appears on a bill, a cart, or an expanded card.</summary>
public sealed record OrderLineRow(
    int Id,
    int LineNo,
    LineType LineType,
    int? ParentOrderItemId,
    int? MenuItemId,
    int? MenuItemVariantId,
    int? DealId,
    string DisplayName,
    string? NameUr,
    string? VariantName,
    int Quantity,
    int UnitPricePaisa,
    int TotalPricePaisa,
    string? Notes,
    DateTime? KotPrintedAtUtc,
    int? KotBatchNo,
    bool IsVoided,
    int VoidedQuantity,
    string? VoidReason)
{
    /// <summary>How many are still being charged for. Zero on a fully voided line.</summary>
    public int BillableQuantity => IsVoided ? 0 : Quantity - VoidedQuantity;

    /// <summary>Some but not all of this line was cancelled after the kitchen had it.</summary>
    public bool IsPartlyVoided => !IsVoided && VoidedQuantity > 0;

    public int BillablePaisa => UnitPricePaisa * BillableQuantity;

    /// <summary>
    /// The dividing line for everything: a line the kitchen has seen can only be voided, one it
    /// has not can be edited or deleted outright.
    /// </summary>
    public bool IsPrinted => KotPrintedAtUtc is not null;

    /// <summary>Components are indented and unpriced; the bundle price sits on the header.</summary>
    public bool IsComponent => LineType == LineType.DealComponent;

    public string PriceText => IsComponent ? "" : Money.Format(BillablePaisa);
}

/// <summary>An order with its lines and its money. What the bill dialog and the cart both read.</summary>
public sealed record OrderDetail(
    int Id,
    int BusinessDayId,
    int OrderNum,
    OrderStatus Status,
    int? OrderStageId,
    string? StageName,
    OrderType OrderType,
    int? AreaId,
    string? AreaName,
    int? TableId,
    string? TableCode,
    string TakenByUserId,
    string TakenByName,
    string? Notes,
    int SubtotalPaisa,
    ChargeType DiscountType,
    decimal? DiscountRate,
    int DiscountPaisa,
    ChargeType ServiceChargeType,
    decimal? ServiceChargeRate,
    int ServiceChargePaisa,
    ChargeType TaxType,
    decimal? TaxRate,
    int TaxPaisa,
    int RoundingAdjustmentPaisa,
    int TotalPaisa,
    bool IsVoided,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc,
    IReadOnlyList<OrderLineRow> Lines,
    string? AssignedWaiterUserId = null,
    string? AssignedWaiterName = null,
    bool CreatorIsWaiter = false)
{
    public bool IsLive => Status is not (OrderStatus.Completed or OrderStatus.Cancelled);

    public bool HasUnprintedLines => Lines.Any(l => !l.IsVoided && !l.IsPrinted);

    public string PlacementLabel =>
        OrderType == OrderType.TakeAway ? "Take-away" : TableCode ?? AreaName ?? "Dine-in";

    /// <summary>"Service charge (5%)" — built from the snapshotted rate, not the current setting.</summary>
    public string? ServiceChargeLabel => ChargeLabel("Service charge", ServiceChargeType, ServiceChargeRate);

    public string? TaxLabel => ChargeLabel("Tax", TaxType, TaxRate);

    public string? DiscountLabel => ChargeLabel("Discount", DiscountType, DiscountRate);

    private static string? ChargeLabel(string name, ChargeType type, decimal? rate) =>
        type == ChargeType.Percent && rate is not null
            ? $"{name} ({rate.Value.ToString("0.##")}%)"
            : name;
}

/// <summary>A table tile on the order-taking grid.</summary>
public sealed record TableTile(
    int Id,
    int AreaId,
    string Code,
    bool IsOccupied,
    int? OrderId,
    int? OrderNum,
    OrderStatus? OrderStatus,
    string? StageName,
    int? OrderTotalPaisa,
    string? TakenByUserId,
    string? TakenByName,
    string? WaiterName = null);

/// <summary>An area-level order — the overflow case, which has no tile of its own.</summary>
public sealed record AreaOrderTile(
    int Id,
    int OrderNum,
    OrderStatus Status,
    string? StageName,
    int TotalPaisa,
    string TakenByUserId,
    string TakenByName,
    string? WaiterName = null);

// ---- cart ----

public enum CartLineKind
{
    Item,
    Deal
}

/// <summary>
/// One line being assembled on screen. Mutable and page-owned: a cart lives entirely in the
/// component until it is sent, so a half-built order never exists as a row.
///
/// Lines already saved carry <see cref="OrderItemId"/>. Lines the kitchen has printed carry
/// <see cref="IsPrinted"/> and are read-only — they can only be voided, which is a separate
/// call because it prints a cancellation slip.
/// </summary>
public sealed class CartLine
{
    public CartLineKind Kind { get; init; } = CartLineKind.Item;

    /// <summary>Set on lines that already exist in the database.</summary>
    public int? OrderItemId { get; init; }

    /// <summary>Set when <see cref="Kind"/> is Item.</summary>
    public int? VariantId { get; init; }

    /// <summary>
    /// The dish this size belongs to. Carried so a menu tile can badge the total across all of
    /// its sizes — one Half plus one Full should read as 2 on the tile, not as nothing.
    /// </summary>
    public int? MenuItemId { get; init; }

    /// <summary>Set when <see cref="Kind"/> is Deal.</summary>
    public int? DealId { get; init; }

    public required string DisplayName { get; init; }
    public string? NameUr { get; init; }
    public string? VariantName { get; init; }
    public required int UnitPricePaisa { get; init; }

    public int Quantity { get; set; } = 1;
    public string? Notes { get; set; }

    /// <summary>
    /// Cancelled units on a line the kitchen already has. Only ever non-zero on a printed line,
    /// because an unprinted one is edited or deleted outright rather than voided.
    /// </summary>
    public int VoidedQuantity { get; init; }

    public bool IsPrinted { get; init; }

    /// <summary>Components of a saved deal, for display only. Never edited directly.</summary>
    public IReadOnlyList<string> ComponentLabels { get; init; } = [];

    /// <summary>What is still on the order after any partial cancel.</summary>
    public int BillableQuantity => Quantity - VoidedQuantity;

    public int LineTotalPaisa => UnitPricePaisa * BillableQuantity;

    /// <summary>Identity for merging repeat taps and for diffing against what is saved.</summary>
    public string Key => Kind == CartLineKind.Deal ? $"d{DealId}" : $"v{VariantId}";
}

/// <summary>Where a new order is being placed. Resolved before the menu screen opens.</summary>
public sealed record OrderPlacement(OrderType OrderType, int? AreaId, int? TableId)
{
    public static OrderPlacement TakeAway { get; } = new(OrderType.TakeAway, null, null);

    public static OrderPlacement Table(int areaId, int tableId) =>
        new(OrderType.DineIn, areaId, tableId);

    /// <summary>The overflow case: a party in the area with no table free.</summary>
    public static OrderPlacement Area(int areaId) => new(OrderType.DineIn, areaId, null);
}

/// <summary>
/// Where a waiter may start dine-in orders: the areas they have in full, and the single tables
/// assigned to them. A table in one of those areas needs no entry of its own.
/// </summary>
public sealed record WaiterReach(IReadOnlySet<int> AreaIds, IReadOnlySet<int> TableIds);

/// <summary>One tile on the menu grid.</summary>
public sealed record MenuTile(
    int Id,
    int CategoryId,
    string NameEng,
    string? NameUr,
    string? ImagePath,
    int VariantCount,
    int DefaultVariantId,
    int DefaultPricePaisa,
    int MinPricePaisa,
    int MaxPricePaisa)
{
    /// <summary>One tap adds it; several sizes need the picker first.</summary>
    public bool NeedsVariantPicker => VariantCount > 1;

    public string PriceText => Money.FormatRange(MinPricePaisa, MaxPricePaisa);
}

/// <summary>A deal tile on the menu grid. Deals have no sizes, so one tap always adds.</summary>
public sealed record DealTile(
    int Id,
    string NameEng,
    string? NameUr,
    string? Description,
    string? ImagePath,
    int PricePaisa,
    IReadOnlyList<string> ComponentLabels)
{
    public string PriceText => Money.Format(PricePaisa);
}

/// <summary>A selectable size in the variant picker.</summary>
public sealed record VariantChoice(
    int Id, string NameEng, string? NameUr, int PricePaisa, bool IsDefault, bool IsAvailable)
{
    public string PriceText => Money.Format(PricePaisa);
}

/// <summary>
/// What a POS code resolved to: one exact size, or a deal. Carries everything a cart line needs,
/// so adding by code is the same line a tap would have made.
/// </summary>
public sealed record CodeMatch(
    CartLineKind Kind,
    int? VariantId,
    int? MenuItemId,
    int? DealId,
    string NameEng,
    string? NameUr,
    string? VariantName,
    int PricePaisa,
    IReadOnlyList<string> ComponentLabels,
    bool IsSellable);

/// <summary>A row in the waiter picker: an active waiter account.</summary>
public sealed record AssignableWaiter(string UserId, string DisplayName, string? WaiterCode);
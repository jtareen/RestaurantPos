using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Components.Common;

namespace RestaurantPos.Web.Services.Inventory;

/// <summary>
/// One item's balance in one room.
///
/// A negative quantity is never rendered as a number anywhere in the UI. It means the kitchen
/// has sold more than the system saw arrive, which is information — but "-0.8 kg" in a stock
/// column reads as a data error rather than as "count this". <see cref="IsShort"/> is what the
/// grid keys the amber badge off.
/// </summary>
public sealed record LocationQuantity(
    int StorageLocationId,
    string LocationName,
    decimal QuantityBase,
    decimal? MinThresholdBase,
    decimal UnitsPerPurchase,
    string PurchaseUnit)
{
    public bool IsShort => QuantityBase < 0;

    public bool IsLow => !IsShort
                         && MinThresholdBase is not null
                         && QuantityBase <= MinThresholdBase;

    public bool IsEmpty => QuantityBase == 0;

    public decimal Entered => Quantities.ToPurchaseUnits(QuantityBase, UnitsPerPurchase);

    /// <summary>"48 kg" — or "short 800 g", which the grid renders as a badge instead.</summary>
    public string Text => IsShort
        ? $"short {Quantities.Text(Math.Abs(QuantityBase), UnitsPerPurchase, PurchaseUnit)}"
        : Quantities.Text(QuantityBase, UnitsPerPurchase, PurchaseUnit);
}

/// <summary>One row of the stock grid: an item, with a cell per active location.</summary>
public sealed record StockGridRow(
    int ItemId,
    string Name,
    int CategoryId,
    string CategoryName,
    string BaseUnit,
    string PurchaseUnit,
    decimal UnitsPerPurchase,
    decimal AvgCostPerBasePaisa,
    decimal? ReorderThresholdBase,
    bool TracksExpiry,
    bool HasExpiringBatch,
    bool IsActive,
    IReadOnlyList<LocationQuantity> Locations)
{
    public decimal TotalBase => Locations.Sum(l => l.QuantityBase);

    /// <summary>Low against the item-wide reorder level, i.e. across every room at once.</summary>
    public bool IsLowOverall => ReorderThresholdBase is not null && TotalBase <= ReorderThresholdBase;

    public bool IsOutOfStock => TotalBase <= 0;

    /// <summary>
    /// Any room low, any room short, low overall, or holding a batch near its date. What the
    /// grid's alert filter matches — everything worth looking at on one screen.
    /// </summary>
    public bool NeedsAttention =>
        NeedsBuying || HasExpiringBatch;

    /// <summary>
    /// Low enough to reorder.
    ///
    /// Deliberately excludes expiry, unlike <see cref="NeedsAttention"/>. A batch going off is
    /// not a reason to buy more — it is a reason to use or write off what is already here, and
    /// that has its own list. Folding the two together put full items on the shopping list with
    /// their quantity beside them, which read as a bug because it was one.
    /// </summary>
    public bool NeedsBuying =>
        IsOutOfStock || IsLowOverall || Locations.Any(l => l.IsLow || l.IsShort);

    /// <summary>
    /// Negatives are included as they are. A kitchen showing minus eight hundred grams really
    /// does reduce what the business is holding, and hiding that would make the valuation
    /// disagree with the ledger it came from.
    /// </summary>
    public int ValuePaisa => (int)decimal.Round(TotalBase * AvgCostPerBasePaisa, 0);

    public string TotalText => Quantities.Text(TotalBase, UnitsPerPurchase, PurchaseUnit);

    public string ValueText => Money.Format(ValuePaisa);

    /// <summary>"Rs 132/kg" — what a base unit costs, shown in the unit the Owner buys in.</summary>
    public string AvgCostText =>
        $"{Money.Format((int)decimal.Round(AvgCostPerBasePaisa * UnitsPerPurchase, 0))}/{PurchaseUnit}";
}

/// <summary>What the stock grid is filtered to.</summary>
public enum StockView
{
    All,
    NeedsAttention,
    OutOfStock,
    Expiring,
    Hidden
}

public sealed record StockGridFilter(
    int? CategoryId = null,
    int? StorageLocationId = null,
    string? Search = null,
    StockView View = StockView.All);

/// <summary>One row of the movement ledger, ready to render.</summary>
public sealed record MovementRow(
    int Id,
    DateTime CreatedAtUtc,
    int ItemId,
    string ItemName,
    MovementType MovementType,
    string LocationName,
    decimal QuantityBase,
    decimal BalanceAfterBase,
    decimal UnitsPerPurchase,
    string PurchaseUnit,
    StockReason? Reason,
    string? Reference,
    string? Notes,
    string ByUserName,
    int? ReversesMovementId)
{
    public bool IsIn => QuantityBase > 0;

    public bool IsReversal => ReversesMovementId is not null;

    /// <summary>"+2 bori", "-500 g". The sign is the whole point, so it is never dropped.</summary>
    public string QuantityText =>
        (IsIn ? "+" : "-") + Quantities.Text(Math.Abs(QuantityBase), UnitsPerPurchase, PurchaseUnit);

    public string BalanceText => Quantities.Text(BalanceAfterBase, UnitsPerPurchase, PurchaseUnit);

    public string TypeLabel => MovementType switch
    {
        MovementType.Opening => "Opening",
        MovementType.Purchase => "Purchase",
        MovementType.PurchaseReturn => "Return",
        MovementType.TransferIn => "Transfer in",
        MovementType.TransferOut => "Transfer out",
        MovementType.Sale => "Sale",
        MovementType.Wastage => "Wastage",
        _ => "Count"
    };

    public string? ReasonLabel => Reason switch
    {
        StockReason.CountCorrection => "Count correction",
        StockReason.Expired => "Expired",
        StockReason.Spoiled => "Spoiled",
        StockReason.Damaged => "Damaged",
        StockReason.Spillage => "Spillage",
        StockReason.StaffMeal => "Staff meal",
        StockReason.Other => "Other",
        _ => null
    };
}

public sealed record MovementFilter(
    int? ItemId = null,
    int? StorageLocationId = null,
    MovementType? MovementType = null,
    DateOnly? From = null,
    DateOnly? To = null);

/// <summary>How close a batch is to being a problem.</summary>
public enum ExpiryStatus
{
    Expired,
    ExpiringSoon,
    Later,
    NoExpiry
}

/// <summary>A lot with stock left in it, in one room.</summary>
public sealed record BatchRow(
    int BatchId,
    int ItemId,
    string ItemName,
    string? BatchCode,
    DateOnly? ExpiryDate,
    int StorageLocationId,
    string LocationName,
    decimal RemainingBase,
    decimal UnitsPerPurchase,
    string PurchaseUnit,
    decimal AvgCostPerBasePaisa,
    ExpiryStatus Status)
{
    public string RemainingText => Quantities.Text(RemainingBase, UnitsPerPurchase, PurchaseUnit);

    public int ValuePaisa => (int)decimal.Round(RemainingBase * AvgCostPerBasePaisa, 0);

    public string ValueText => Money.Format(ValuePaisa);

    /// <summary>Negative once it is past. "Expires in 2 days" / "Expired 3 days ago".</summary>
    public int? DaysLeft(DateOnly today) =>
        ExpiryDate is null ? null : ExpiryDate.Value.DayNumber - today.DayNumber;
}

/// <summary>
/// One stock movement between two locations, as the history shows it.
///
/// A transfer is two rows in the ledger, which is correct but reads badly on its own —
/// "-5 kg Store" and "+5 kg Kitchen" with nothing tying them together. stock_transfer exists as
/// a header precisely so history can show it as the one thing it was.
/// </summary>
public sealed record TransferRow(
    int Id,
    DateTime CreatedAtUtc,
    int ItemId,
    string ItemName,
    string FromLocationName,
    string ToLocationName,
    decimal QuantityBase,
    decimal UnitsPerPurchase,
    string PurchaseUnit,
    string? Notes,
    string ByUserName)
{
    public string QuantityText => Quantities.Text(QuantityBase, UnitsPerPurchase, PurchaseUnit);
}

/// <summary>A dish that consumes this item, for the deactivation gate and the item drawer.</summary>
public sealed record RecipeUsage(
    int MenuItemId, string MenuItemName, string VariantName, decimal QuantityBase);

/// <summary>Everything the item drawer shows above its tabs.</summary>
public sealed record ItemDetail(
    int Id,
    string Name,
    int CategoryId,
    string CategoryName,
    UnitPreset UnitPreset,
    string BaseUnit,
    string PurchaseUnit,
    decimal UnitsPerPurchase,
    decimal? ReorderThresholdBase,
    decimal AvgCostPerBasePaisa,
    bool TracksExpiry,
    int ExpiryWarningDays,
    int? PreferredSupplierId,
    string? PreferredSupplierName,
    bool IsActive,
    IReadOnlyList<LocationQuantity> Locations,
    IReadOnlyList<RecipeUsage> UsedIn,
    int? LastPurchaseUnitCostPaisa,
    DateOnly? LastPurchaseDate)
{
    public decimal TotalBase => Locations.Sum(l => l.QuantityBase);

    public int ValuePaisa => (int)decimal.Round(TotalBase * AvgCostPerBasePaisa, 0);

    public string TotalText => Quantities.Text(TotalBase, UnitsPerPurchase, PurchaseUnit);

    /// <summary>The deactivation gate, surfaced where the Owner will look when it fires.</summary>
    public bool CanDeactivate => UsedIn.Count == 0;

    public string? LastPurchaseText => LastPurchaseUnitCostPaisa is null
        ? null
        : $"{Money.Format((int)decimal.Round(LastPurchaseUnitCostPaisa.Value * UnitsPerPurchase, 0))}" +
          $"/{PurchaseUnit} on {LastPurchaseDate:dd MMM}";
}

/// <summary>The six numbers on the inventory overview, in one query pass.</summary>
public sealed record InventorySummary(
    int NeedsBuyingCount,
    int OutOfStockCount,
    int StockValuePaisa,
    int ExpiringCount,
    int ExpiredCount,
    int WastageThisMonthPaisa,
    int PendingDeductionCount)
{
    public string StockValueText => Money.Format(StockValuePaisa);
    public string WastageText => Money.Format(WastageThisMonthPaisa);

    public bool AllClear => NeedsBuyingCount == 0 && ExpiringCount == 0 && ExpiredCount == 0;
}

/// <summary>
/// Base units in, purchase units out.
///
/// The database thinks in grams and the Owner thinks in kilos, and every screen that shows a
/// quantity has to bridge that. One place, so "48 kg" and "48000 g" never both appear.
/// </summary>
public static class Quantities
{
    public static decimal ToPurchaseUnits(decimal quantityBase, decimal unitsPerPurchase) =>
        unitsPerPurchase <= 0 ? quantityBase : decimal.Round(quantityBase / unitsPerPurchase, 3);

    public static decimal ToBaseUnits(decimal quantityEntered, decimal unitsPerPurchase) =>
        decimal.Round(quantityEntered * unitsPerPurchase, 3);

    /// <summary>Trailing zeros trimmed: 4.500 reads as "4.5 kg", not "4.500 kg".</summary>
    public static string Text(decimal quantityBase, decimal unitsPerPurchase, string purchaseUnit) =>
        $"{ToPurchaseUnits(quantityBase, unitsPerPurchase):0.###} {purchaseUnit}".TrimEnd();
}
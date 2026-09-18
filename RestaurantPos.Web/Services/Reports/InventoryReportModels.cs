using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Components.Common;
using RestaurantPos.Web.Services.Inventory;

namespace RestaurantPos.Web.Services.Reports;

/// <summary>
/// One thing to buy.
///
/// Carries what the Owner needs standing in the market: how much is left, how much he said he
/// wanted, who he usually buys it from, and what he paid last time.
/// </summary>
public sealed record ShoppingRow(
    int ItemId,
    string Name,
    string CategoryName,
    decimal OnHandBase,
    decimal? ThresholdBase,
    decimal UnitsPerPurchase,
    string PurchaseUnit,
    string? SupplierName,
    decimal? LastCostPerBasePaisa,
    DateOnly? LastBoughtOn)
{
    public bool IsOut => OnHandBase <= 0;

    public string OnHandText => Quantities.Text(Math.Max(OnHandBase, 0), UnitsPerPurchase, PurchaseUnit);

    /// <summary>
    /// How far below the level he set it has fallen. Not a suggestion of how much to buy — only
    /// he knows whether he is stocking for a wedding or a Tuesday.
    /// </summary>
    public decimal ShortBase =>
        ThresholdBase is decimal threshold ? Math.Max(threshold - OnHandBase, 0) : 0;

    public string ShortText =>
        ShortBase <= 0 ? "—" : Quantities.Text(ShortBase, UnitsPerPurchase, PurchaseUnit);

    /// <summary>Last purchase rate, in the unit he buys in — the figure he will haggle against.</summary>
    public string? LastCostText =>
        LastCostPerBasePaisa is null
            ? null
            : $"{Money.Format((int)Math.Round(LastCostPerBasePaisa.Value * UnitsPerPurchase, 0))}/{PurchaseUnit}";
}

/// <summary>One item's holding in one room, valued.</summary>
public sealed record ValuationRow(
    int ItemId,
    string Name,
    string CategoryName,
    int StorageLocationId,
    string LocationName,
    decimal QuantityBase,
    decimal UnitsPerPurchase,
    string PurchaseUnit,
    decimal AvgCostPerBasePaisa)
{
    public bool IsShort => QuantityBase < 0;

    public string QuantityText => Quantities.Text(QuantityBase, UnitsPerPurchase, PurchaseUnit);

    /// <summary>
    /// Negatives count as they are. A kitchen showing minus eight hundred grams really does
    /// reduce what the business holds, and hiding it would make the valuation disagree with the
    /// ledger it came from.
    /// </summary>
    public int ValuePaisa => (int)Math.Round(QuantityBase * AvgCostPerBasePaisa, 0);

    public string ValueText => Money.Format(ValuePaisa);
}

/// <summary>What one item lost, to one reason.</summary>
public sealed record WastageRow(
    int ItemId,
    string Name,
    StockReason Reason,
    decimal QuantityBase,
    decimal UnitsPerPurchase,
    string PurchaseUnit,
    int ValuePaisa)
{
    public string QuantityText => Quantities.Text(QuantityBase, UnitsPerPurchase, PurchaseUnit);

    public string ValueText => Money.Format(ValuePaisa);

    public string ReasonLabel => Reason switch
    {
        StockReason.Expired => "Expired",
        StockReason.Spoiled => "Spoiled",
        StockReason.Damaged => "Damaged",
        StockReason.Spillage => "Spillage",
        StockReason.StaffMeal => "Staff meal",
        StockReason.CountCorrection => "Count correction",
        _ => "Other"
    };
}

/// <summary>What the kitchen ate, by item.</summary>
public sealed record ConsumptionRow(
    int ItemId,
    string Name,
    string CategoryName,
    decimal QuantityBase,
    decimal UnitsPerPurchase,
    string PurchaseUnit,
    int CostPaisa)
{
    public string QuantityText => Quantities.Text(QuantityBase, UnitsPerPurchase, PurchaseUnit);

    public string CostText => Money.Format(CostPaisa);
}

/// <summary>A line of the purchase summary — one supplier, or one item, over the period.</summary>
public sealed record PurchaseSummaryRow(
    string Name,
    int BillCount,
    decimal QuantityBase,
    decimal UnitsPerPurchase,
    string? PurchaseUnit,
    int ValuePaisa)
{
    /// <summary>Only meaningful grouped by item — a supplier's mixed sacks and litres do not add up.</summary>
    public string? QuantityText =>
        PurchaseUnit is null ? null : Quantities.Text(QuantityBase, UnitsPerPurchase, PurchaseUnit);

    public string ValueText => Money.Format(ValuePaisa);
}

/// <summary>How the purchase summary is grouped.</summary>
public enum PurchaseGrouping
{
    Supplier,
    Item
}
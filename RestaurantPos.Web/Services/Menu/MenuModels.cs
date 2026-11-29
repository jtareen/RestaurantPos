using RestaurantPos.Web.Components.Common;

namespace RestaurantPos.Web.Services.Menu;

/// <summary>
/// Read models for the menu screens. Projections, not entities: the page never holds a tracked
/// row from a disposed context.
/// </summary>
public sealed record CategoryRow(
    int Id,
    string NameEng,
    string? NameUr,
    bool IsActive,
    int SortOrder,
    int ActiveItemCount,
    int TotalItemCount);

public sealed record MenuItemRow(
    int Id,
    int CategoryId,
    string NameEng,
    string? NameUr,
    string? ImagePath,
    bool IsActive,
    bool IsAvailable,
    bool SendsToKitchen,
    int SortOrder,
    int VariantCount,
    int DefaultPricePaisa,
    int MinPricePaisa,
    int MaxPricePaisa,
    int AvailableVariantCount,
    int? KitchenStationId,
    string? KitchenName,
    IReadOnlyList<string> Codes)
{
    /// <summary>One price when there is one size, a range when there are several.</summary>
    public string PriceText => Money.FormatRange(MinPricePaisa, MaxPricePaisa);

    /// <summary>
    /// Every size is 86'd but the item itself is still on. Worth showing: the item looks
    /// available in this list yet nothing under it can be ordered.
    /// </summary>
    public bool AllVariantsUnavailable => VariantCount > 0 && AvailableVariantCount == 0;
}

public sealed record VariantRow(
    int Id,
    int MenuItemId,
    string NameEng,
    string? NameUr,
    int PricePaisa,
    bool IsDefault,
    bool IsAvailable,
    int SortOrder,
    int DealCount,
    int RecipeLineCount = 0,
    decimal FoodCostPaisa = 0m,
    string? Code = null)
{
    public bool HasRecipe => RecipeLineCount > 0;

    /// <summary>
    /// Computed from what the ingredients currently average, never stored. A typed-in figure
    /// goes stale the week after someone enters it; this one moves with the purchase prices it
    /// came from.
    /// </summary>
    public int FoodCostRounded => (int)Math.Round(FoodCostPaisa, 0, MidpointRounding.AwayFromZero);

    public string FoodCostText => Money.Format(FoodCostRounded);

    /// <summary>
    /// What is left of the price after the ingredients. The number that decides whether a dish
    /// is worth cooking, and the reason the recipe is worth entering at all.
    /// </summary>
    public int? MarginPercent =>
        PricePaisa <= 0 || !HasRecipe
            ? null
            : (int)Math.Round((PricePaisa - FoodCostPaisa) * 100m / PricePaisa);
}

public sealed record DealRow(
    int Id,
    string NameEng,
    string? NameUr,
    string? Description,
    int PricePaisa,
    string? ImagePath,
    bool IsAvailable,
    int SortOrder,
    int ComponentCount,
    int ComponentsValuePaisa,
    string? Code = null)
{
    /// <summary>What the same items would cost ordered separately, minus the bundle price.</summary>
    public int SavingPaisa => ComponentsValuePaisa - PricePaisa;
}

public sealed record DealComponentRow(
    int Id,
    int MenuItemVariantId,
    string ItemName,
    string VariantName,
    int Quantity,
    int UnitPricePaisa)
{
    public int LineTotalPaisa => Quantity * UnitPricePaisa;
}

/// <summary>One choosable line in the deal composition picker.</summary>
public sealed record VariantOption(
    int VariantId,
    string CategoryName,
    string ItemName,
    string VariantName,
    int PricePaisa)
{
    public string Label => $"{ItemName} · {VariantName} — {Money.Format(PricePaisa)}";
}

/// <summary>
/// A component being edited. Mutable and page-owned: composition is assembled locally and
/// written in one go, so a half-built deal never reaches the database.
/// </summary>
public sealed class DealComponentDraft
{
    public required int VariantId { get; init; }
    public required string ItemName { get; init; }
    public required string VariantName { get; init; }
    public required int UnitPricePaisa { get; init; }
    public int Quantity { get; set; } = 1;

    public int LineTotalPaisa => Quantity * UnitPricePaisa;
}

// ---- recipes ----

/// <summary>One choosable line in the ingredient picker.</summary>
public sealed record IngredientOption(
    int InventoryItemId,
    string Name,
    string CategoryName,
    string BaseUnit,
    decimal AvgCostPerBasePaisa)
{
    /// <summary>"Rs 3/g" — what one base unit costs, so the picker shows its own arithmetic.</summary>
    public string CostText =>
        $"{Money.Format((int)Math.Round(AvgCostPerBasePaisa, 0, MidpointRounding.AwayFromZero))}/{BaseUnit}";
}

/// <summary>One ingredient line of a saved recipe.</summary>
public sealed record RecipeLineRow(
    int Id,
    int InventoryItemId,
    string Name,
    string BaseUnit,
    decimal QuantityBase,
    decimal AvgCostPerBasePaisa)
{
    public decimal LineCostPaisa => QuantityBase * AvgCostPerBasePaisa;

    public string QuantityText => $"{QuantityBase:0.###} {BaseUnit}";
}

/// <summary>
/// An ingredient line being edited. Mutable and page-owned, exactly like DealComponentDraft:
/// the whole recipe is assembled locally and written in one go, so a half-built one never
/// reaches the database.
/// </summary>
public sealed class RecipeLineDraft
{
    public required int InventoryItemId { get; init; }
    public required string Name { get; init; }
    public required string BaseUnit { get; init; }

    /// <summary>Carried for the live cost line. The service reads the real one on save.</summary>
    public required decimal AvgCostPerBasePaisa { get; init; }

    /// <summary>In the ingredient's base unit — grams, millilitres, pieces.</summary>
    public decimal QuantityBase { get; set; }

    public decimal LineCostPaisa => QuantityBase * AvgCostPerBasePaisa;
}

/// <summary>What a variant needs to exist. Used when creating an item and its first size together.</summary>
public sealed record VariantDraft(string NameEng, string? NameUr, int PricePaisa, string? Code = null);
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
    int SortOrder,
    int VariantCount,
    int DefaultPricePaisa,
    int MinPricePaisa,
    int MaxPricePaisa,
    int AvailableVariantCount)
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
    int DealCount);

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
    int ComponentsValuePaisa)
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

/// <summary>What a variant needs to exist. Used when creating an item and its first size together.</summary>
public sealed record VariantDraft(string NameEng, string? NameUr, int PricePaisa);
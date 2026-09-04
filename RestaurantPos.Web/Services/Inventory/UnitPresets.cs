using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Inventory;

/// <summary>
/// One button on the "How do you buy &amp; use it?" step.
///
/// <see cref="FixedFactor"/> null means the Owner has to say how many base units are in one
/// purchase unit — nobody but him knows how many pieces are in a pack. Where it is set, the
/// conversion is arithmetic and the field is locked, because a kilo is a thousand grams and
/// letting someone type otherwise only creates a way to be wrong.
/// </summary>
public sealed record UnitPresetOption(
    UnitPreset Preset,
    string Label,
    string PurchaseUnit,
    string BaseUnit,
    decimal? FixedFactor,
    string? FactorLabel,
    string? Hint,
    bool UnitsEditable = false)
{
    public bool NeedsFactor => FixedFactor is null;
}

/// <summary>
/// The unit system, defined once.
///
/// <b>Where this lives, and why.</b> Units belong to the <em>item</em>, not to the purchase.
/// The base unit is the spine of the entire ledger — every quantity in <c>stock_movement</c>,
/// <c>inventory_stock</c>, <c>recipe_line</c>, every batch balance and every valuation is
/// expressed in it — so it has to be one fact per ingredient, decided once, and frozen the
/// moment anything moves. A purchase cannot define it, because a purchase is one event out of
/// thousands and the recipe that consumes the stock knows nothing about which bill it came in on.
///
/// What the purchase side gets instead is an <em>override of the entry unit</em>. Flour is
/// normally bought by the bori, but this week it came in 5 kg bags — so the line carries
/// "5 bag" plus its own conversion factor, converts to base once on save, and snapshots both.
/// The columns for that already exist: <c>entered_unit_snapshot</c> and
/// <c>units_per_purchase_snapshot</c> on both <c>purchase_line</c> and <c>stock_movement</c>.
/// Nothing in the schema changes; the purchase form just stops assuming the item's default.
///
/// So: the item says what a gram means, and the bill says what you counted in.
/// </summary>
public static class UnitPresets
{
    public static readonly IReadOnlyList<UnitPresetOption> All =
    [
        new(UnitPreset.KgG, "kg → g", "kg", "g", 1000m, null,
            "Buy in kilos, use in grams. Recipes can call for 250 g."),

        new(UnitPreset.LitreMl, "liter → ml", "liter", "ml", 1000m, null,
            "Buy in liters, use in millilitres."),

        new(UnitPreset.DozenPcs, "dozen → pcs", "dozen", "pcs", 12m, null,
            "Buy by the dozen, use by the piece."),

        new(UnitPreset.PackPcs, "pack → pcs", "pack", "pcs", null, "Pieces per pack",
            "Buy a pack — tell us how many pieces are in 1 pack."),

        new(UnitPreset.BoxPcs, "box → pcs", "box", "pcs", null, "Pieces per box",
            "Buy a box — tell us how many pieces are in 1 box."),

        new(UnitPreset.CartonBottles, "carton → bottles", "carton", "bottles", null, "Bottles per carton",
            "Buy a carton — tell us how many bottles are in 1 carton."),

        new(UnitPreset.KgOnly, "kg only", "kg", "kg", 1m, null,
            "Bought and used in kilos. No smaller unit."),

        new(UnitPreset.LitreOnly, "liter only", "liter", "liter", 1m, null,
            "Bought and used in liters. No smaller unit."),

        new(UnitPreset.PcsOnly, "pcs only", "pcs", "pcs", 1m, null,
            "Counted in pieces, bought and used the same way."),

        new(UnitPreset.Custom, "Custom…", "", "", null, "Base units per purchase unit",
            "Name both units yourself, then say how many of the small one make one of the big one.",
            UnitsEditable: true)
    ];

    public static UnitPresetOption For(UnitPreset preset) =>
        All.First(o => o.Preset == preset);

    /// <summary>
    /// Turns a preset plus whatever the Owner typed into the three columns the item stores.
    ///
    /// The custom fields are ignored entirely for a fixed preset, so a form that leaves stale
    /// text behind when he switches from Custom back to kg → g cannot save the wrong thing.
    /// </summary>
    public static (string PurchaseUnit, string BaseUnit, decimal UnitsPerPurchase) Resolve(
        UnitPreset preset,
        string? customPurchaseUnit = null,
        string? customBaseUnit = null,
        decimal? factor = null)
    {
        var option = For(preset);

        var purchaseUnit = option.UnitsEditable
            ? (customPurchaseUnit ?? "").Trim()
            : option.PurchaseUnit;

        var baseUnit = option.UnitsEditable
            ? (customBaseUnit ?? "").Trim()
            : option.BaseUnit;

        var units = option.FixedFactor ?? factor ?? 0m;

        return (purchaseUnit, baseUnit, units);
    }

    /// <summary>
    /// Whether what the Owner picked can actually be saved, with the message he should see.
    /// Returns null when it is fine.
    ///
    /// This is form validation, not a rule — <c>InventoryItemAdminService</c> re-checks the
    /// resolved values on the way in, because a screen is not a gate.
    /// </summary>
    public static string? Validate(
        UnitPreset preset,
        string? customPurchaseUnit,
        string? customBaseUnit,
        decimal? factor)
    {
        var option = For(preset);

        if (option.UnitsEditable)
        {
            if (string.IsNullOrWhiteSpace(customPurchaseUnit))
            {
                return "What do you buy it in? (bori, box, tin…)";
            }

            if (string.IsNullOrWhiteSpace(customBaseUnit))
            {
                return "What do you use it in? (g, pcs, slice…)";
            }
        }

        if (!option.NeedsFactor) return null;

        return factor is > 0
            ? null
            : $"{option.FactorLabel} — enter a number above zero.";
    }

    /// <summary>
    /// Presets that mean "one unit, no conversion". The form hides the factor box for these,
    /// and the stock screens show a single figure rather than "48 kg (48000 g)".
    /// </summary>
    public static bool IsSingleUnit(UnitPreset preset) =>
        preset is UnitPreset.KgOnly or UnitPreset.LitreOnly or UnitPreset.PcsOnly;
}
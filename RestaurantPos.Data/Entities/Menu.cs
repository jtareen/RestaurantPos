namespace RestaurantPos.Data.Entities;

/// <summary>Top-level menu grouping (BBQ, Karahi, Beverages). Soft delete only.</summary>
public class MenuCategory
{
    public int Id { get; set; }

    public string NameEng { get; set; } = "";

    /// <summary>Falls back to NameEng when null.</summary>
    public string? NameUr { get; set; }

    /// <summary>Soft delete. Categories are the spine of every sales report.</summary>
    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public ICollection<MenuItem> MenuItems { get; set; } = new List<MenuItem>();
}

/// <summary>
/// A dish. Carries no price - pricing lives entirely on MenuItemVariant.
/// Service-layer invariant: every MenuItem has at least one variant.
/// </summary>
public class MenuItem
{
    public int Id { get; set; }

    public int MenuCategoryId { get; set; }

    public string NameEng { get; set; } = "";

    /// <summary>Used for Urdu receipt rasterisation.</summary>
    public string? NameUr { get; set; }

    /// <summary>Relative path. Never image bytes.</summary>
    public string? ImagePath { get; set; }

    /// <summary>Soft delete - admin removed it from the menu permanently.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Temporary 86. Reversible one-tap toggle. Distinct from IsActive.</summary>
    public bool IsAvailable { get; set; } = true;

    /// <summary>
    /// Whether this appears on the kitchen ticket. False for anything handed over at the counter
    /// — bottled drinks, packaged sweets — which the kitchen has no work to do for.
    ///
    /// Affects the printed document only. Every line is still dispatched at confirm, still
    /// deducts stock, and still counts for the "new items" badge; a counter line is simply
    /// dispatched to the person already looking at the order rather than to a printer.
    ///
    /// On the item rather than the category: a milkshake is made at the counter and a hot coffee
    /// may not be, and both live under Drinks.
    /// </summary>
    public bool SendsToKitchen { get; set; } = true;

    /// <summary>
    /// Which kitchen makes this. Null is the default kitchen, which is how every item behaved
    /// before kitchens existed. Always null while <see cref="SendsToKitchen"/> is false: a
    /// counter item reaches no kitchen at all.
    /// </summary>
    public int? KitchenStationId { get; set; }

    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public MenuCategory MenuCategory { get; set; } = null!;
    public KitchenStation? KitchenStation { get; set; }
    public ICollection<MenuItemVariant> Variants { get; set; } = new List<MenuItemVariant>();
}

/// <summary>
/// A kitchen an item is made in (Grill, Tandoor, Bar). Named "station" so it cannot be mistaken
/// for the inventory "Kitchen" storage location, which is about where stock sits, not who cooks.
///
/// Owner-managed and optional: none exist until the owner adds one, and an item without one goes
/// to the default kitchen. Hard-deleted, and only while no item points at it.
/// </summary>
public class KitchenStation
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public ICollection<MenuItem> MenuItems { get; set; } = new List<MenuItem>();
}

/// <summary>
/// Size or portion, and the only place a menu price is stored.
/// Hard-deletable: order lines snapshot everything they need, so the FK back here is SetNull.
/// No IsActive - a soft-delete flag would overlap with hard deletion.
/// </summary>
public class MenuItemVariant
{
    public int Id { get; set; }

    public int MenuItemId { get; set; }

    public string NameEng { get; set; } = "";

    public string? NameUr { get; set; }

    /// <summary>Integer paisa. Editing this is always safe - order lines hold their own snapshot.</summary>
    public int PricePaisa { get; set; }

    /// <summary>Exactly one default per item, enforced by a partial unique index.</summary>
    public bool IsDefault { get; set; }

    /// <summary>Temporary 86 for this size only.</summary>
    public bool IsAvailable { get; set; } = true;

    /// <summary>
    /// Optional short code typed on the POS to add exactly this size. Stored upper-case so
    /// "b12" and "B12" are one code; unique across sizes and deals together.
    /// </summary>
    public string? Code { get; set; }

    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public MenuItem MenuItem { get; set; } = null!;
    public ICollection<DealItem> DealItems { get; set; } = new List<DealItem>();
    public ICollection<RecipeLine> RecipeLines { get; set; } = new List<RecipeLine>();
}

/// <summary>
/// Fixed-price bundle. Hard-deletable, same reasoning as variants.
/// No IsActive - IsAvailable covers both nightly 86 and seasonal parking.
/// </summary>
public class Deal
{
    public int Id { get; set; }

    public string NameEng { get; set; } = "";

    public string? NameUr { get; set; }

    public string? Description { get; set; }

    /// <summary>Bundle price in paisa. Not derived from components.</summary>
    public int PricePaisa { get; set; }

    /// <summary>Relative path.</summary>
    public string? ImagePath { get; set; }

    public bool IsAvailable { get; set; } = true;

    /// <summary>Optional POS code. Shares one namespace with variant codes; stored upper-case.</summary>
    public string? Code { get; set; }

    public int SortOrder { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public ICollection<DealItem> DealItems { get; set; } = new List<DealItem>();
}

/// <summary>
/// Deal component. Points at a variant, not an item, so portion size is unambiguous.
/// Restrict on the variant FK is the database-level enforcement of the
/// "cannot delete a variant that is inside a deal" gate.
/// </summary>
public class DealItem
{
    public int Id { get; set; }

    public int DealId { get; set; }

    public int MenuItemVariantId { get; set; }

    public int Quantity { get; set; } = 1;

    public Deal Deal { get; set; } = null!;
    public MenuItemVariant MenuItemVariant { get; set; } = null!;
}
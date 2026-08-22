using RestaurantPos.Data.Enums;

namespace RestaurantPos.Data.Entities;

/// <summary>
/// Settings that belong to a person rather than to the restaurant.
///
/// Its own table rather than columns on <c>AspNetUsers</c>: Identity owns that schema, and every
/// column added to it has to survive whatever a future Identity migration does. A row here is
/// also optional — a user who has never changed anything simply has no row, and the defaults on
/// this class are what they get.
///
/// Nothing here is ever snapshotted onto an order. These are preferences about a screen, not
/// facts about a sale, so no bill, ticket or report can be affected by one.
/// </summary>
public class UserPreference
{
    /// <summary>ApplicationUser.Id. Primary key — one row per person, no surrogate id.</summary>
    public string UserId { get; set; } = "";

    /// <summary>
    /// Which name the POS and the order pad put on a menu tile and a cart line.
    ///
    /// English by default, because every menu item has an English name and not every one has an
    /// Urdu name. An item missing its Urdu name falls back to English whatever this says.
    /// </summary>
    public DisplayLanguage MenuLanguage { get; set; } = DisplayLanguage.English;

    public DateTime? UpdatedAtUtc { get; set; }
}
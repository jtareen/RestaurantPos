namespace RestaurantPos.Data.Entities;

/// <summary>
/// The printing settings, as one row of JSON.
///
/// A table per printer would be a table that only ever holds two rows and would need a migration
/// every time a printer gains a setting. Nothing queries it — the whole document is read once at
/// startup and written by one settings page — so it is stored the way it is written.
/// </summary>
public class PrintingSettingsRecord
{
    public const string SingletonKey = "printing";

    public string Key { get; set; } = SingletonKey;

    /// <summary>Serialised <c>PrintingOptions</c>. Deliberately opaque to this project.</summary>
    public string Payload { get; set; } = "{}";

    public DateTime UpdatedAtUtc { get; set; }
}
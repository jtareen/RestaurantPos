namespace RestaurantPos.Web.Services.Backup;

/// <summary>
/// The first entry in every artifact, and the thing restore reads before it touches anything.
/// Written once and never edited, so it is a record.
/// </summary>
public sealed record BackupManifest
{
    public const string FileName = "manifest.json";
    public const string DumpEntryName = "database.dump";
    public const string MediaPrefix = "media/";

    /// <summary>
    /// Layout of the artifact itself. Bumped only if the zip stops containing what it contains
    /// today, so an old app can say "this is newer than me" instead of half-reading it.
    /// </summary>
    public int FormatVersion { get; init; } = 1;

    public string AppVersion { get; init; } = "";

    /// <summary>Last applied EF migration. The version check that matters on restore.</summary>
    public string MigrationId { get; init; } = "";

    /// <summary>
    /// Every applied migration, not just the last. Two branches can produce different histories
    /// ending at the same name, and this is how that gets caught.
    /// </summary>
    public IReadOnlyList<string> Migrations { get; init; } = [];

    public DateTime CreatedAtUtc { get; init; }

    public string Trigger { get; init; } = "Manual";

    public string DatabaseName { get; init; } = "";

    /// <summary>Server version the dump came from, e.g. "18.4".</summary>
    public string PostgresVersion { get; init; } = "";

    /// <summary>Tool that produced it. A restore reads this before choosing pg_restore.</summary>
    public string PgDumpVersion { get; init; } = "";

    /// <summary>Verified before restore. A truncated copy off a yanked USB fails here, not midway.</summary>
    public string DumpSha256 { get; init; } = "";

    public long DumpBytes { get; init; }

    public int MediaFileCount { get; init; }

    public long MediaBytes { get; init; }

    /// <summary>
    /// Optional. Shown on the restore confirmation so the owner can tell a backup from before a
    /// mistake apart from one taken after it — a date alone does not answer that.
    /// </summary>
    public IReadOnlyDictionary<string, long> RowCounts { get; init; } =
        new Dictionary<string, long>();
}
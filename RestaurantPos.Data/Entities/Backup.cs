namespace RestaurantPos.Data.Entities;

/// <summary>
/// Backup settings, as one row of JSON — same shape and reasoning as
/// <see cref="PrintingSettingsRecord"/>. Nothing queries into it, it is read once and written by
/// one settings page, so it is stored the way it is written.
/// </summary>
public class BackupSettingsRecord
{
    public const string SingletonKey = "backup";

    public string Key { get; set; } = SingletonKey;

    /// <summary>Serialised <c>BackupSettings</c>. Deliberately opaque to this project.</summary>
    public string Payload { get; set; } = "{}";

    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>
/// One attempted backup. A real table rather than part of the settings document, because this is
/// the answer to "when was the last one, and did it reach the USB?" — which the owner asks about
/// backups that have long since been pruned off disk.
///
/// A failed attempt is recorded too. A gap in this table would look identical to a machine that
/// was switched off, and the two need to be told apart.
/// </summary>
public class BackupHistoryEntry
{
    public long Id { get; set; }

    /// <summary>File name of the artifact, without any directory.</summary>
    public string FileName { get; set; } = "";

    public DateTime CreatedAtUtc { get; set; }

    public long SizeBytes { get; set; }

    /// <summary>Manual, DayClose, Scheduled, PreRestore, PreReset.</summary>
    public string Trigger { get; set; } = "Manual";

    public bool Succeeded { get; set; }

    /// <summary>
    /// A one-off written to a drive the owner chose at the time, or streamed to their browser.
    /// Retention never touches these — deleting a copy somebody deliberately made is not pruning.
    /// </summary>
    public bool IsAdHoc { get; set; }

    /// <summary>
    /// Per-destination outcome, serialised. Partial success is the common failure here — the
    /// local copy lands and the USB is not plugged in — and it has to be visible.
    /// </summary>
    public string DestinationsJson { get; set; } = "[]";

    /// <summary>Set when <see cref="Succeeded"/> is false. What the owner is shown.</summary>
    public string? Error { get; set; }

    /// <summary>Last applied EF migration at the time of the backup. Restore compares against it.</summary>
    public string? MigrationId { get; set; }

    public string? AppVersion { get; set; }

    public int MediaFileCount { get; set; }
}
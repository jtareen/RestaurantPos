namespace RestaurantPos.Web.Services.Backup;

/// <summary>Where a destination writes, and how it is found again.</summary>
public enum BackupDestinationKind
{
    /// <summary>A fixed path on this machine.</summary>
    LocalFolder,

    /// <summary>
    /// A USB drive, matched on its volume label rather than its letter. E: today is F: tomorrow
    /// depending on what else is plugged in, and a backup that quietly went to the wrong drive is
    /// worse than one that did not run.
    /// </summary>
    RemovableDrive
}

public sealed class BackupDestination
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>What the owner sees. "Backup drive", "D: drive", not a path.</summary>
    public string Label { get; set; } = "";

    public BackupDestinationKind Kind { get; set; } = BackupDestinationKind.LocalFolder;

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Absolute path for <see cref="BackupDestinationKind.LocalFolder"/>. For a removable drive
    /// this is the folder within it, so the stick does not fill its root.
    /// </summary>
    public string Path { get; set; } = "";

    /// <summary>Set for removable drives. How the drive is recognised when it reappears.</summary>
    public string? VolumeLabel { get; set; }

    /// <summary>How many artifacts to keep here. Removable drives can hold far more than they need.</summary>
    public int KeepCopies { get; set; } = 30;

    /// <summary>
    /// A drive that was not connected when a scheduled backup ran leaves the run flagged, and the
    /// page offers to copy the missed artifacts across next time it appears.
    /// </summary>
    public bool Optional => Kind == BackupDestinationKind.RemovableDrive;
}

/// <summary>
/// The owner-facing half of backup configuration, stored as one JSON row.
/// </summary>
public sealed class BackupSettings
{
    public List<BackupDestination> Destinations { get; set; } = [];

    /// <summary>
    /// Closing the business day is the natural trigger: the data is consistent and the restaurant
    /// is winding down. This is the one that actually runs most days.
    /// </summary>
    public bool BackupOnDayClose { get; set; } = true;

    /// <summary>Fallback for the nights nobody closes the day.</summary>
    public bool NightlyEnabled { get; set; } = true;

    public TimeOnly NightlyTime { get; set; } = new(3, 0);

    /// <summary>
    /// How old the newest backup may get before the page says so. Two days covers a closed
    /// Monday without crying wolf.
    /// </summary>
    public int StaleAfterHours { get; set; } = 48;

    /// <summary>The first run has nowhere to write, so give it somewhere sensible.</summary>
    public static BackupSettings Default() => new()
    {
        Destinations =
        [
            new BackupDestination
            {
                Id = "local",
                Label = "This computer",
                Kind = BackupDestinationKind.LocalFolder,
                Path = @"C:\RestaurantPos\backups",
                KeepCopies = 14
            }
        ]
    };
}
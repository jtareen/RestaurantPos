namespace RestaurantPos.Web.Services.Backup;

/// <summary>
/// Bound from the "Backup" section of appsettings. Deployment concerns only — where the Postgres
/// client tools are and where the artifact is assembled. Anything the owner picks (folders,
/// schedule, how many copies to keep) lives in the database instead, like printing settings.
/// </summary>
public sealed class BackupOptions
{
    public const string SectionName = "Backup";

    /// <summary>
    /// Folder holding pg_dump.exe and pg_restore.exe. Leave null to discover them: first beside
    /// the application, then the newest <c>C:\Program Files\PostgreSQL\{version}\bin</c>, then PATH.
    ///
    /// Shipping them beside the application is what to do for a client install, because then the
    /// tool version is pinned to something tested rather than to whatever the machine has.
    /// </summary>
    public string? PostgresBinPath { get; set; }

    /// <summary>
    /// Scratch space. The dump and the zip are assembled here, then moved to each destination, so
    /// a destination never sees a half-written file. Wants room for roughly twice the database.
    /// </summary>
    public string WorkPath { get; set; } = @"C:\RestaurantPos\backup-work";

    /// <summary>
    /// Ceiling on a single pg_dump or pg_restore run. Fifteen minutes is far beyond a restaurant
    /// database; it exists so a tool waiting on a lock is killed rather than hanging the app.
    /// </summary>
    public int ToolTimeoutSeconds { get; set; } = 900;

    /// <summary>Extension for the artifact. It is a zip; the extension keeps owners out of it.</summary>
    public string FileExtension { get; set; } = ".rpbak";

    /// <summary>
    /// How the app comes back after a restore. Manual until the installer sets it up as a
    /// Windows Service, at which point this becomes Service.
    /// </summary>
    public RestartMode RestartMode { get; set; } = RestartMode.Manual;

    /// <summary>Ceiling on an uploaded artifact, for the restore-from-file path.</summary>
    public long MaxUploadBytes { get; set; } = 4L * 1024 * 1024 * 1024;

}
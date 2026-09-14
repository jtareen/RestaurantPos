using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using RestaurantPos.Data;
using RestaurantPos.Web.Services.BusinessDays;
using RestaurantPos.Web.Services.Media;

namespace RestaurantPos.Web.Services.Backup;

/// <summary>An artifact sitting in a destination, ready to restore.</summary>
public sealed record AvailableBackup(
    string DestinationId, string DestinationLabel, string Name, long SizeBytes, DateTime CreatedAtUtc);

/// <summary>What the confirmation dialog shows before anything is touched.</summary>
public sealed record RestorePreview(
    BackupManifest Manifest,
    bool ChecksumOk,
    bool VersionOk,
    string? VersionProblem,
    IReadOnlyList<BlockingOrder> BlockingOrders,
    bool NeedsMigration)
{
    public bool CanProceed => ChecksumOk && VersionOk;
}

public sealed record RestoreOutcome(bool Succeeded, string? Error, bool RestartScheduled);

/// <summary>
/// Replaces the live database and media folder with the contents of an artifact.
///
/// The order of operations is the whole design, and it is deliberately paranoid: nothing
/// destructive happens until the artifact has been verified and a safety backup exists. Every
/// step before <c>pg_restore</c> is reversible by doing nothing.
/// </summary>
public sealed class RestoreService
{
    private static readonly JsonSerializerOptions Serializer = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly IDbContextFactory<AppDbContext> _contexts;
    private readonly PgToolRunner _pg;
    private readonly BackupService _backups;
    private readonly BackupSettingsStore _settings;
    private readonly BackupStoreFactory _stores;
    private readonly BusinessDayService _businessDays;
    private readonly MaintenanceState _maintenance;
    private readonly IAppRestarter _restarter;
    private readonly CacheFlusher _caches;
    private readonly BackupOptions _options;
    private readonly ImageOptions _images;
    private readonly IConfiguration _configuration;
    private readonly ILogger<RestoreService> _logger;
    /// <summary>
    /// Static because this service is scoped — it depends on BusinessDayService, which needs the
    /// circuit's user. One restore at a time across the whole app, regardless of who started it.
    /// </summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public RestoreService(
        IDbContextFactory<AppDbContext> contexts,
        PgToolRunner pg,
        BackupService backups,
        BackupSettingsStore settings,
        BackupStoreFactory stores,
        BusinessDayService businessDays,
        MaintenanceState maintenance,
        IAppRestarter restarter,
        CacheFlusher caches,
        IOptions<BackupOptions> options,
        IOptions<ImageOptions> images,
        IConfiguration configuration,
        ILogger<RestoreService> logger)
    {
        _contexts = contexts;
        _pg = pg;
        _backups = backups;
        _settings = settings;
        _stores = stores;
        _businessDays = businessDays;
        _maintenance = maintenance;
        _restarter = restarter;
        _caches = caches;
        _options = options.Value;
        _images = images.Value;
        _configuration = configuration;
        _logger = logger;
    }

    public string? Status { get; private set; }

    public bool IsRunning => Status is not null;

    // ---- listing ----

    /// <summary>Everything restorable, across every reachable destination, newest first.</summary>
    public async Task<IReadOnlyList<AvailableBackup>> AvailableAsync(CancellationToken ct = default)
    {
        var available = new List<AvailableBackup>();

        foreach (var destination in _settings.Current.Destinations)
        {
            var store = _stores.Create(destination);

            try
            {
                if (!await store.IsAvailableAsync(ct)) continue;

                foreach (var entry in await store.ListAsync(ct))
                {
                    available.Add(new AvailableBackup(
                        destination.Id, store.Label, entry.Name, entry.SizeBytes, entry.CreatedAtUtc));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Couldn't list {Destination}", store.Label);
            }
        }

        // The same artifact exists in several destinations. One row per file, from wherever it
        // was found first — the owner is choosing a backup, not a copy of one.
        return available
            .GroupBy(entry => entry.Name)
            .Select(group => group.First())
            .OrderByDescending(entry => entry.CreatedAtUtc)
            .ToList();
    }

    // ---- staging and inspection ----

    /// <summary>
    /// Copies an artifact out of a destination into the work folder. Restoring reads the file
    /// several times, and a USB drive being pulled halfway through is a real scenario.
    /// </summary>
    public async Task<string> StageFromDestinationAsync(
        string destinationId, string name, CancellationToken ct = default)
    {
        var destination = _settings.Current.Destinations
            .FirstOrDefault(d => d.Id == destinationId)
            ?? throw new InvalidOperationException("That destination is no longer configured.");

        var store = _stores.Create(destination);

        var staged = NewWorkFile(name);

        await using var source = await store.OpenAsync(name, ct);
        await using var target = File.Create(staged);

        await source.CopyToAsync(target, ct);

        return staged;
    }

    public async Task<string> StageFromStreamAsync(
        Stream upload, string name, CancellationToken ct = default)
    {
        var staged = NewWorkFile(BackupNames.IsSafe(name) ? name : $"upload{_options.FileExtension}");

        await using var target = File.Create(staged);

        await upload.CopyToAsync(target, ct);

        return staged;
    }

    /// <summary>
    /// Reads the manifest, verifies the dump, and checks the artifact against this app and this
    /// restaurant's current state. Nothing here writes anything.
    /// </summary>
    public async Task<RestorePreview> InspectAsync(string artifactPath, CancellationToken ct = default)
    {
        using var zip = ZipFile.OpenRead(artifactPath);

        var manifestEntry = zip.GetEntry(BackupManifest.FileName)
            ?? throw new InvalidOperationException(
                "That file isn't a Restaurant POS backup — it has no manifest.");

        BackupManifest manifest;

        await using (var stream = manifestEntry.Open())
        {
            manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(stream, Serializer, ct)
                ?? throw new InvalidOperationException("The backup's manifest couldn't be read.");
        }

        var dumpEntry = zip.GetEntry(BackupManifest.DumpEntryName)
            ?? throw new InvalidOperationException("The backup has no database in it.");

        string actualHash;

        await using (var stream = dumpEntry.Open())
        {
            actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        }

        var checksumOk = string.Equals(actualHash, manifest.DumpSha256, StringComparison.OrdinalIgnoreCase);

        var (versionOk, versionProblem, needsMigration) = await CheckVersionAsync(manifest, ct);

        var blocking = await _businessDays.ListBlockingOrdersAsync(ct);

        return new RestorePreview(
            manifest, checksumOk, versionOk, versionProblem, blocking, needsMigration);
    }

    /// <summary>
    /// A backup from a newer build carries migrations this app has never heard of, and restoring
    /// it would leave a schema the code cannot read. Older is fine — that is what MigrateAsync is
    /// for, and it is the normal case after an update.
    /// </summary>
    private async Task<(bool Ok, string? Problem, bool NeedsMigration)> CheckVersionAsync(
        BackupManifest manifest, CancellationToken ct)
    {
        if (manifest.FormatVersion > new BackupManifest().FormatVersion)
        {
            return (false, "This backup was made by a newer version of the app.", false);
        }

        await using var db = await _contexts.CreateDbContextAsync(ct);

        var known = db.Database.GetMigrations().ToHashSet();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToHashSet();

        var unknown = manifest.Migrations.Where(m => !known.Contains(m)).ToList();

        if (unknown.Count > 0)
        {
            return (false,
                $"This backup is from a newer version of the app ({unknown.Count} unknown database " +
                "change(s)). Update the till first, then restore.",
                false);
        }

        var missing = applied.Except(manifest.Migrations).ToList();

        return (true, null, missing.Count > 0);
    }

    // ---- the restore ----

    public async Task<RestoreOutcome> RestoreAsync(
        string artifactPath, bool force = false, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);

        var entered = false;

        try
        {
            Status = "Checking the backup";

            var preview = await InspectAsync(artifactPath, ct);

            if (!preview.ChecksumOk)
            {
                return new RestoreOutcome(false,
                    "This backup file is damaged — the database inside doesn't match its checksum. " +
                    "Try another copy.", false);
            }

            if (!preview.VersionOk)
            {
                return new RestoreOutcome(false, preview.VersionProblem, false);
            }

            if (preview.BlockingOrders.Count > 0 && !force)
            {
                var count = preview.BlockingOrders.Count;

                return new RestoreOutcome(false,
                    $"{count} order{(count == 1 ? " is" : "s are")} still open. Complete or cancel " +
                    "them first — a restore ends the session and anything unsaved on a waiter's " +
                    "phone is lost.", false);
            }

            // Non-negotiable and deliberately before maintenance mode, so it runs against a
            // working app. If this fails, nothing has been touched yet.
            Status = "Taking a safety backup first";

            var safety = await _backups.CreateAsync(
                new BackupRequest { Trigger = BackupTrigger.PreRestore }, ct);

            if (!safety.Succeeded)
            {
                return new RestoreOutcome(false,
                    $"Couldn't take a safety backup first, so the restore was stopped. {safety.Error}",
                    false);
            }

            _logger.LogWarning(
                "Restoring {Artifact}; safety backup is {Safety}",
                Path.GetFileName(artifactPath), safety.FileName);

            _maintenance.Enter("Restoring a backup.");
            entered = true;

            var work = Path.Combine(_options.WorkPath, $"restore-{Guid.NewGuid():N}"[..16]);

            Directory.CreateDirectory(work);

            try
            {
                Status = "Unpacking";
                _maintenance.Update("Unpacking the backup.");

                var dumpPath = Path.Combine(work, BackupManifest.DumpEntryName);
                var mediaPath = Path.Combine(work, "media");

                Unpack(artifactPath, dumpPath, mediaPath, ct);

                Status = "Closing connections";
                _maintenance.Update("Closing open connections.");

                await TerminateOtherConnectionsAsync(ct);

                Status = "Restoring the database";
                _maintenance.Update("Restoring the database. Don't switch the computer off.");

                var restore = await _pg.RestoreAsync(dumpPath, ct);

                if (!restore.Succeeded)
                {
                    // --single-transaction means the database is untouched. Say so, because the
                    // owner's first thought will be that they have lost everything.
                    _logger.LogError("pg_restore failed: {Message}", restore.Message);

                    return new RestoreOutcome(false,
                        $"The restore failed and nothing was changed. {restore.Message}", false);
                }

                Status = "Restoring images";
                _maintenance.Update("Restoring images.");

                SwapMedia(mediaPath);

                Status = "Updating the database schema";

                await MigrateAsync(ct);

                Status = "Finishing";

                await _caches.FlushAsync(ct);

                _logger.LogWarning("Restore of {Artifact} completed", Path.GetFileName(artifactPath));

                _maintenance.Update("Restore finished. Restarting.");

                await _restarter.RestartAsync(ct);

                // Manual mode leaves the overlay up deliberately — the app is running on caches
                // that no longer match the database, so it must not be released back to staff.
                return new RestoreOutcome(true, null, _restarter.CanRestart);
            }
            finally
            {
                TryDeleteFolder(work);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Restore failed");

            if (entered) _maintenance.Exit();

            return new RestoreOutcome(false, ex.Message, false);
        }
        finally
        {
            Status = null;
            Gate.Release();
        }
    }

    // ---- steps ----

    private static void Unpack(string artifactPath, string dumpPath, string mediaPath, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(artifactPath);

        var dump = zip.GetEntry(BackupManifest.DumpEntryName)
            ?? throw new InvalidOperationException("The backup has no database in it.");

        dump.ExtractToFile(dumpPath, overwrite: true);

        Directory.CreateDirectory(mediaPath);

        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (!entry.FullName.StartsWith(BackupManifest.MediaPrefix, StringComparison.Ordinal)) continue;
            if (entry.Name.Length == 0) continue;

            var relative = entry.FullName[BackupManifest.MediaPrefix.Length..];
            var target = Path.GetFullPath(Path.Combine(mediaPath, relative));

            // A zip can carry ../ in an entry name. Anything resolving outside the target folder
            // is a crafted archive, not a backup.
            if (!target.StartsWith(Path.GetFullPath(mediaPath), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The backup contains an unsafe file path.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            entry.ExtractToFile(target, overwrite: true);
        }
    }

    /// <summary>
    /// pg_restore --clean cannot drop a table another session holds a lock on, and every idle
    /// Blazor circuit holds a pooled connection. This is what makes the restore possible rather
    /// than a five-minute wait ending in a timeout.
    /// </summary>
    private async Task TerminateOtherConnectionsAsync(CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection")!;
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database;

        await using var connection = new NpgsqlConnection(connectionString);

        await connection.OpenAsync(ct);

        await using var command = new NpgsqlCommand(
            """
            SELECT pg_terminate_backend(pid)
            FROM pg_stat_activity
            WHERE datname = @db AND pid <> pg_backend_pid()
            """, connection);

        command.Parameters.AddWithValue("db", database ?? "");

        var killed = 0;

        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) killed++;
        }

        // Otherwise EF hands out connections from the pool that the server has already dropped.
        NpgsqlConnection.ClearAllPools();

        _logger.LogWarning("Terminated {Count} database connection(s) for the restore", killed);
    }

    /// <summary>
    /// Moved rather than copied file by file, so the folder is either wholly old or wholly new.
    /// The previous folder is kept until the swap succeeds, then removed.
    /// </summary>
    private void SwapMedia(string restoredMedia)
    {
        var root = Path.TrimEndingDirectorySeparator(_images.RootPath);
        var retired = $"{root}.old-{DateTime.Now:yyyyMMdd-HHmmss}";

        Directory.CreateDirectory(Path.GetDirectoryName(root)!);

        try
        {
            if (Directory.Exists(root)) Directory.Move(root, retired);

            Directory.Move(restoredMedia, root);
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "Couldn't swap the media folder; putting the old one back");

            if (!Directory.Exists(root) && Directory.Exists(retired)) Directory.Move(retired, root);

            // Not fatal. The database is restored and correct; some dish photos are missing,
            // which the owner can see and fix by re-uploading.
            return;
        }

        TryDeleteFolder(retired);
    }

    /// <summary>
    /// A backup from before an update restores an older schema. Bringing it forward is the normal
    /// case, not an error.
    /// </summary>
    private async Task MigrateAsync(CancellationToken ct)
    {
        await using var db = await _contexts.CreateDbContextAsync(ct);

        var pending = await db.Database.GetPendingMigrationsAsync(ct);

        if (!pending.Any()) return;

        _logger.LogWarning("Applying {Count} migration(s) after the restore", pending.Count());

        await db.Database.MigrateAsync(ct);
    }

    // ---- helpers ----

    private string NewWorkFile(string name)
    {
        var folder = Path.Combine(_options.WorkPath, "staging");

        Directory.CreateDirectory(folder);

        return Path.Combine(folder, $"{Guid.NewGuid():N}-{Path.GetFileName(name)}");
    }

    /// <summary>Staged copies are large. Cleared whenever the page is opened.</summary>
    public void ClearStaging()
    {
        var folder = Path.Combine(_options.WorkPath, "staging");

        if (!Directory.Exists(folder)) return;

        foreach (var file in Directory.EnumerateFiles(folder))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // In use by a restore still running. It will be cleared next time.
            }
        }
    }

    private void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Couldn't clean {Path}", path);
        }
    }
}
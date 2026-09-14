using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Media;

namespace RestaurantPos.Web.Services.Backup;

/// <summary>Why a backup ran. Recorded so a manual copy can be told from a nightly one.</summary>
public static class BackupTrigger
{
    public const string Manual = "Manual";
    public const string DayClose = "DayClose";
    public const string Scheduled = "Scheduled";
    public const string PreRestore = "PreRestore";
    public const string PreReset = "PreReset";
}

public sealed record DestinationOutcome(string Id, string Label, bool Written, string? Error);

public sealed record BackupResult(
    bool Succeeded,
    string FileName,
    long SizeBytes,
    IReadOnlyList<DestinationOutcome> Destinations,
    string? Error)
{
    public int WrittenCount => Destinations.Count(d => d.Written);

    public bool Partial => Succeeded && Destinations.Any(d => !d.Written);
}

public sealed record BackupRequest
{
    public string Trigger { get; init; } = BackupTrigger.Manual;

    /// <summary>
    /// Null means every enabled destination. A subset is what the Backup now dialog sends when
    /// the owner unticks one.
    /// </summary>
    public IReadOnlyCollection<string>? DestinationIds { get; init; }

    /// <summary>
    /// A folder chosen at the time — a USB root, or anywhere else on this machine. Written in
    /// addition to the configured destinations and never pruned.
    /// </summary>
    public string? AdHocFolder { get; init; }
}

/// <summary>
/// Produces an artifact and hands it to each destination.
///
/// Singleton, with a gate: two backups running at once would share the work folder and produce
/// two half-written files. The gate is also what makes a manual click during the nightly run
/// wait rather than collide.
/// </summary>
public sealed class BackupService
{
    private static readonly JsonSerializerOptions Serializer = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private readonly IDbContextFactory<AppDbContext> _contexts;
    private readonly PgToolRunner _pg;
    private readonly BackupSettingsStore _settings;
    private readonly BackupStoreFactory _stores;
    private readonly BackupOptions _options;
    private readonly ImageOptions _images;
    private readonly ILogger<BackupService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public BackupService(
        IDbContextFactory<AppDbContext> contexts,
        PgToolRunner pg,
        BackupSettingsStore settings,
        BackupStoreFactory stores,
        IOptions<BackupOptions> options,
        IOptions<ImageOptions> images,
        ILogger<BackupService> logger)
    {
        _contexts = contexts;
        _pg = pg;
        _settings = settings;
        _stores = stores;
        _options = options.Value;
        _images = images.Value;
        _logger = logger;
    }

    /// <summary>Drives the progress line on the settings page. Null when nothing is running.</summary>
    public string? Status { get; private set; }

    public bool IsRunning => Status is not null;

    public async Task<BackupResult> CreateAsync(BackupRequest request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);

        var createdAt = DateTime.UtcNow;
        var fileName = "";

        try
        {
            Status = "Checking the database";

            await _pg.EnsureToolsAreUsableAsync(ct);

            var work = Path.Combine(_options.WorkPath, Guid.NewGuid().ToString("N")[..8]);

            Directory.CreateDirectory(work);

            try
            {
                fileName = BackupNames.Build(_pg.DatabaseName, createdAt, _options.FileExtension);

                var dumpPath = Path.Combine(work, BackupManifest.DumpEntryName);

                Status = "Backing up the database";

                var dump = await _pg.DumpAsync(dumpPath, ct);

                if (!dump.Succeeded)
                {
                    throw new InvalidOperationException($"pg_dump failed. {dump.Message}");
                }

                Status = "Collecting images";

                var manifest = await BuildManifestAsync(dumpPath, createdAt, request.Trigger, ct);

                Status = "Packing";

                var artifact = Path.Combine(work, fileName);

                await PackAsync(artifact, dumpPath, manifest, ct);

                var size = new FileInfo(artifact).Length;

                Status = "Copying to destinations";

                var outcomes = await FanOutAsync(artifact, fileName, request, ct);

                // Every destination failing is a failed backup, whatever the dump did. An artifact
                // that exists only in a folder about to be deleted has not protected anything.
                var succeeded = outcomes.Any(o => o.Written);

                var error = succeeded
                    ? null
                    : outcomes.FirstOrDefault(o => o.Error is not null)?.Error
                      ?? "No destination accepted the backup.";

                await RecordAsync(new BackupHistoryEntry
                {
                    FileName = fileName,
                    CreatedAtUtc = createdAt,
                    SizeBytes = size,
                    Trigger = request.Trigger,
                    Succeeded = succeeded,
                    IsAdHoc = request.AdHocFolder is not null,
                    DestinationsJson = JsonSerializer.Serialize(outcomes, Serializer),
                    Error = error,
                    MigrationId = manifest.MigrationId,
                    AppVersion = manifest.AppVersion,
                    MediaFileCount = manifest.MediaFileCount
                }, ct);

                if (succeeded)
                {
                    Status = "Tidying up";

                    await PruneAsync(request, ct);
                }

                _logger.LogInformation(
                    "Backup {FileName} ({Size} bytes) written to {Count} of {Total} destinations",
                    fileName, size, outcomes.Count(o => o.Written), outcomes.Count);

                return new BackupResult(succeeded, fileName, size, outcomes, error);
            }
            finally
            {
                TryDeleteFolder(work);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backup failed");

            await RecordAsync(new BackupHistoryEntry
            {
                FileName = fileName,
                CreatedAtUtc = createdAt,
                Trigger = request.Trigger,
                Succeeded = false,
                Error = Shorten(ex.Message)
            }, CancellationToken.None);

            return new BackupResult(false, fileName, 0, [], Shorten(ex.Message));
        }
        finally
        {
            Status = null;
            _gate.Release();
        }
    }

    // ---- artifact ----

    private async Task<BackupManifest> BuildManifestAsync(
        string dumpPath, DateTime createdAt, string trigger, CancellationToken ct)
    {
        await using var db = await _contexts.CreateDbContextAsync(ct);

        var migrations = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();

        var media = MediaFiles().ToList();

        var counts = new Dictionary<string, long>
        {
            ["orders"] = await db.Orders.CountAsync(ct),
            ["order_items"] = await db.OrderItems.CountAsync(ct),
            ["menu_items"] = await db.MenuItems.CountAsync(ct),
            ["purchases"] = await db.Purchases.CountAsync(ct),
            ["expenses"] = await db.Expenses.CountAsync(ct),
            ["inventory_items"] = await db.InventoryItems.CountAsync(ct)
        };

        return new BackupManifest
        {
            AppVersion = AppVersion(),
            MigrationId = migrations.LastOrDefault() ?? "",
            Migrations = migrations,
            CreatedAtUtc = createdAt,
            Trigger = trigger,
            DatabaseName = _pg.DatabaseName,
            PostgresVersion = await _pg.ServerVersionAsync(ct),
            PgDumpVersion = _pg.Tools().Version,
            DumpSha256 = await Sha256Async(dumpPath, ct),
            DumpBytes = new FileInfo(dumpPath).Length,
            MediaFileCount = media.Count,
            MediaBytes = media.Sum(file => file.Length),
            RowCounts = counts
        };
    }

    private IEnumerable<FileInfo> MediaFiles()
    {
        if (!Directory.Exists(_images.RootPath)) yield break;

        foreach (var file in new DirectoryInfo(_images.RootPath)
                     .EnumerateFiles("*", SearchOption.AllDirectories))
        {
            yield return file;
        }
    }

    /// <summary>
    /// The dump is already compressed and the images are WebP, so both go in stored. Compressing
    /// them a second time costs minutes on a counter PC and saves nothing.
    /// </summary>
    private async Task PackAsync(
        string artifactPath, string dumpPath, BackupManifest manifest, CancellationToken ct)
    {
        await using var file = File.Create(artifactPath);

        using var zip = new ZipArchive(file, ZipArchiveMode.Create);

        var manifestEntry = zip.CreateEntry(BackupManifest.FileName, CompressionLevel.Optimal);

        await using (var writer = manifestEntry.Open())
        {
            await JsonSerializer.SerializeAsync(writer, manifest, Serializer, ct);
        }

        zip.CreateEntryFromFile(dumpPath, BackupManifest.DumpEntryName, CompressionLevel.NoCompression);

        var root = Path.TrimEndingDirectorySeparator(_images.RootPath);

        foreach (var media in MediaFiles())
        {
            ct.ThrowIfCancellationRequested();

            var relative = Path.GetRelativePath(root, media.FullName).Replace('\\', '/');

            zip.CreateEntryFromFile(
                media.FullName,
                $"{BackupManifest.MediaPrefix}{relative}",
                CompressionLevel.NoCompression);
        }
    }

    // ---- destinations ----

    private async Task<List<DestinationOutcome>> FanOutAsync(
        string artifact, string fileName, BackupRequest request, CancellationToken ct)
    {
        var outcomes = new List<DestinationOutcome>();

        foreach (var destination in Chosen(request))
        {
            var store = _stores.Create(destination);

            try
            {
                if (!await store.IsAvailableAsync(ct))
                {
                    // Expected for a USB that is not plugged in, so it is not logged as an error.
                    outcomes.Add(new DestinationOutcome(
                        destination.Id, store.Label, false, "Not connected."));

                    continue;
                }

                await store.SaveAsync(fileName, artifact, ct);

                outcomes.Add(new DestinationOutcome(destination.Id, store.Label, true, null));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Couldn't write the backup to {Destination}", store.Label);

                outcomes.Add(new DestinationOutcome(
                    destination.Id, store.Label, false, Shorten(ex.Message)));
            }
        }

        if (request.AdHocFolder is { Length: > 0 } folder)
        {
            var destination = AdHoc(folder);
            var store = _stores.Create(destination);

            try
            {
                await store.SaveAsync(fileName, artifact, ct);

                outcomes.Add(new DestinationOutcome(destination.Id, store.Label, true, null));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Couldn't write the backup to {Folder}", folder);

                outcomes.Add(new DestinationOutcome(
                    destination.Id, store.Label, false, Shorten(ex.Message)));
            }
        }

        return outcomes;
    }

    private IEnumerable<BackupDestination> Chosen(BackupRequest request) =>
        _settings.Current.Destinations.Where(destination =>
            destination.Enabled
            && (request.DestinationIds is null || request.DestinationIds.Contains(destination.Id)));

    private static BackupDestination AdHoc(string folder) => new()
    {
        Id = "adhoc",
        Label = folder,
        Kind = BackupDestinationKind.LocalFolder,
        Path = folder
    };

    // ---- retention ----

    /// <summary>
    /// Per destination, newest first, delete past the keep count. Only ever runs against the
    /// configured destinations: a one-off copy was a deliberate act and is never pruned.
    /// </summary>
    private async Task PruneAsync(BackupRequest request, CancellationToken ct)
    {
        foreach (var destination in Chosen(request))
        {
            if (destination.KeepCopies <= 0) continue;

            var store = _stores.Create(destination);

            try
            {
                if (!await store.IsAvailableAsync(ct)) continue;

                var stale = (await store.ListAsync(ct))
                    .OrderByDescending(entry => entry.CreatedAtUtc)
                    .Skip(destination.KeepCopies)
                    .ToList();

                foreach (var entry in stale)
                {
                    await store.DeleteAsync(entry.Name, ct);

                    _logger.LogInformation(
                        "Pruned {Name} from {Destination}", entry.Name, store.Label);
                }
            }
            catch (Exception ex)
            {
                // Never let tidying up turn a good backup into a failed one.
                _logger.LogWarning(ex, "Couldn't prune {Destination}", store.Label);
            }
        }
    }

    // ---- reads for the settings page ----

    public async Task<IReadOnlyList<BackupHistoryEntry>> RecentAsync(
        int take = 20, CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateDbContextAsync(ct);

        return await db.BackupHistory
            .AsNoTracking()
            .OrderByDescending(entry => entry.CreatedAtUtc)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task<BackupHistoryEntry?> LastSuccessfulAsync(CancellationToken ct = default)
    {
        await using var db = await _contexts.CreateDbContextAsync(ct);

        return await db.BackupHistory
            .AsNoTracking()
            .Where(entry => entry.Succeeded)
            .OrderByDescending(entry => entry.CreatedAtUtc)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Which destination currently holds a given artifact, for the download link.</summary>
    public async Task<BackupDestination?> FindHolderAsync(string fileName, CancellationToken ct = default)
    {
        if (!BackupNames.IsSafe(fileName)) return null;

        foreach (var destination in _settings.Current.Destinations)
        {
            var store = _stores.Create(destination);

            try
            {
                if (!await store.IsAvailableAsync(ct)) continue;

                var entries = await store.ListAsync(ct);

                if (entries.Any(entry => entry.Name == fileName)) return destination;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Couldn't list {Destination}", store.Label);
            }
        }

        return null;
    }

    // ---- helpers ----

    private async Task RecordAsync(BackupHistoryEntry entry, CancellationToken ct)
    {
        try
        {
            await using var db = await _contexts.CreateDbContextAsync(ct);

            db.BackupHistory.Add(entry);

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            // The artifact is already on disk. Losing the history row is a cosmetic failure and
            // must not be reported as a failed backup.
            _logger.LogError(ex, "Couldn't record backup history for {FileName}", entry.FileName);
        }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);

        var hash = await SHA256.HashDataAsync(file, ct);

        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string AppVersion() =>
        Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
        ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString()
        ?? "0.0.0";

    private static string Shorten(string message) =>
        message.Length <= 900 ? message : message[..900];

    private void TryDeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException ex)
        {
            // Left behind for the next run to trip over at worst. Not worth failing a good backup.
            _logger.LogWarning(ex, "Couldn't clean the backup work folder {Path}", path);
        }
    }
}
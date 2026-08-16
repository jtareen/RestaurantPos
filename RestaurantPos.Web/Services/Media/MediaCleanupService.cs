using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Web.Services.Media;

/// <summary>
/// One place that can name every image key still in use. The sweeper asks every registered
/// source, so adding company settings later means adding an implementation — not remembering to
/// edit the sweeper, which is the version of this that eventually deletes the logo.
/// </summary>
public interface IImageReferenceSource
{
    Task<IReadOnlyCollection<string>> GetReferencedKeysAsync(CancellationToken ct = default);
}

/// <summary>Menu items and deals. Hidden rows count — a soft-deleted item may be restored.</summary>
public sealed class MenuImageReferenceSource(IDbContextFactory<AppDbContext> factory) : IImageReferenceSource
{
    public async Task<IReadOnlyCollection<string>> GetReferencedKeysAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var items = await db.Set<MenuItem>().AsNoTracking()
            .Where(i => i.ImagePath != null)
            .Select(i => i.ImagePath!)
            .ToListAsync(ct);

        var deals = await db.Set<Deal>().AsNoTracking()
            .Where(d => d.ImagePath != null)
            .Select(d => d.ImagePath!)
            .ToListAsync(ct);

        return items.Concat(deals).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}

public sealed record MediaSweepResult(int Scanned, int Deleted, long BytesFreed);

/// <summary>
/// Deletes image files nothing points at.
///
/// Orphans arrive three ways: an image is replaced, an upload happens and the dialog is
/// cancelled, and a deal is hard-deleted. At roughly 40KB a file, a thousand orphans is 40MB, so
/// this is not urgent — it exists as something an owner can run, not a job that runs itself.
/// The grace period is what keeps it from deleting a file that was uploaded thirty seconds ago
/// into a dialog nobody has saved yet.
/// </summary>
public sealed class MediaCleanupService(
    ImageStorageService storage,
    IEnumerable<IImageReferenceSource> sources,
    ILogger<MediaCleanupService> logger)
{
    public async Task<MediaSweepResult> SweepAsync(
        TimeSpan? grace = null, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - (grace ?? TimeSpan.FromDays(1));

        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var source in sources)
        {
            foreach (var key in await source.GetReferencedKeysAsync(ct))
            {
                referenced.Add(key);
            }
        }

        var root = storage.RootPath;

        if (!Directory.Exists(root))
        {
            return new MediaSweepResult(0, 0, 0);
        }

        var scanned = 0;
        var deleted = 0;
        var freed = 0L;

        foreach (var path in Directory.EnumerateFiles(root, "*.webp", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            scanned++;

            var key = Path.GetRelativePath(root, path).Replace('\\', '/');

            if (referenced.Contains(key)) continue;

            var info = new FileInfo(path);

            if (info.LastWriteTimeUtc > cutoff) continue;

            try
            {
                var size = info.Length;
                info.Delete();

                deleted++;
                freed += size;
            }
            catch (IOException ex)
            {
                // Locked or already gone. It will come up again on the next sweep.
                logger.LogWarning(ex, "Could not delete orphaned image {Key}", key);
            }
        }

        logger.LogInformation(
            "Media sweep: {Scanned} scanned, {Deleted} deleted, {Bytes} bytes freed",
            scanned, deleted, freed);

        return new MediaSweepResult(scanned, deleted, freed);
    }
}
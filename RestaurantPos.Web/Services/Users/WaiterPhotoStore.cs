using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RestaurantPos.Data;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Media;

namespace RestaurantPos.Web.Services.Users;

/// <summary>
/// Waiter photos, kept as one file per waiter at waiters/&lt;user id&gt;.webp under the media
/// folder. Whether the file exists is the whole record, so there is no column that could
/// disagree with the disk.
///
/// Uploads go through <see cref="ImageStorageService.SaveAsync"/> like item photos, which stages
/// a processed file under items/. Saving the waiter copies that file into place; cancelling
/// leaves it for <see cref="MediaCleanupService"/>, exactly as with a cancelled item upload.
/// </summary>
public sealed class WaiterPhotoStore(
    ImageStorageService images,
    IOptions<ImageOptions> options,
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    ILogger<WaiterPhotoStore> logger)
{
    private const string Folder = "waiters";

    /// <summary>
    /// The media key for a waiter's photo, whether or not it exists. Null for an id that is not
    /// a GUID, so nothing typed can ever become a path.
    /// </summary>
    public static string? KeyFor(string? userId) =>
        Guid.TryParse(userId, out var id) ? $"{Folder}/{id:D}.webp" : null;

    /// <summary>
    /// URL of the waiter's photo, or null when they have none. The version is the file's write
    /// time: /media is served as immutable for a year, and this file keeps its name when the
    /// photo is replaced, so without it browsers would go on showing the old face.
    /// </summary>
    public string? UrlFor(string? userId)
    {
        var key = KeyFor(userId);
        if (key is null) return null;

        try
        {
            var file = new FileInfo(PathFor(key));

            return file.Exists
                ? $"{options.Value.RequestPath}/{key}?v={file.LastWriteTimeUtc.Ticks}"
                : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <param name="stagedKey">What the upload field returned, e.g. "items/9f3a….webp".</param>
    public async Task<OperationResult> SaveAsync(
        string userId, string stagedKey, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        var key = KeyFor(userId);

        if (key is null || !ImageStorageService.IsValidKey(stagedKey))
        {
            return OperationResult.Fail("InvalidPhoto", "That photo can't be used. Choose it again.");
        }

        var source = PathFor(stagedKey);
        var destination = PathFor(key);

        try
        {
            if (!File.Exists(source))
            {
                return OperationResult.Fail("InvalidPhoto", "That photo is no longer there. Choose it again.");
            }

            // Created here rather than at startup: a reset clears the media folder, and this
            // folder is not one ImageStorageService knows to recreate.
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            var staging = $"{destination}.{Guid.NewGuid():N}.tmp";

            await using (var from = File.OpenRead(source))
            await using (var to = File.Create(staging))
            {
                await from.CopyToAsync(to, ct);
            }

            // A fresh write time on every save, so the URL version always moves with the photo.
            File.SetLastWriteTimeUtc(staging, DateTime.UtcNow);

            // Atomic on the same volume, so a tablet loading the POS never sees half a photo.
            File.Move(staging, destination, overwrite: true);

            return OperationResult.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Failed to store the photo for waiter {UserId}", userId);
            return OperationResult.Fail("PhotoNotSaved", "Couldn't save that photo. Try again.");
        }
    }

    /// <summary>For a waiter just created, whose id the create call does not hand back.</summary>
    public async Task<OperationResult> SaveForCodeAsync(
        string waiterCode, string stagedKey, CancellationToken ct = default)
    {
        // Sign-in names are the waiter code, and Identity's normaliser upper-cases them.
        var normalised = waiterCode.Trim().ToUpperInvariant();

        await using var db = await factory.CreateDbContextAsync(ct);

        var userId = await db.Users.AsNoTracking()
            .Where(u => u.NormalizedUserName == normalised)
            .Select(u => u.Id)
            .FirstOrDefaultAsync(ct);

        return userId is null
            ? OperationResult.Fail("InvalidPhoto", "Couldn't find that waiter to attach the photo.")
            : await SaveAsync(userId, stagedKey, ct);
    }

    public async Task<OperationResult> RemoveAsync(string userId)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        var key = KeyFor(userId);
        if (key is null) return OperationResult.Success;

        try
        {
            File.Delete(PathFor(key));
            return OperationResult.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Failed to remove the photo for waiter {UserId}", userId);
            return OperationResult.Fail("PhotoNotSaved", "Couldn't remove that photo. Try again.");
        }
    }

    private string PathFor(string key) =>
        Path.Combine(images.RootPath, key.Replace('/', Path.DirectorySeparatorChar));

    private async Task<OperationResult> RequireOwnerAsync()
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        return userId is null || !isOwner
            ? OperationResult.Fail("Forbidden", "Only the owner can change waiter photos.")
            : OperationResult.Success;
    }
}

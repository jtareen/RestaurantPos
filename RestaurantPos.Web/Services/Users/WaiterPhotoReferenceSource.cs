using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Web.Services.Media;

namespace RestaurantPos.Web.Services.Users;

/// <summary>
/// Waiter photos. The sweep scans every folder under the media root, so without this it would
/// delete each photo a day after it was saved. Deactivated waiters count — they may come back.
/// </summary>
public sealed class WaiterPhotoReferenceSource(IDbContextFactory<AppDbContext> factory) : IImageReferenceSource
{
    public async Task<IReadOnlyCollection<string>> GetReferencedKeysAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var ids = await db.Users.AsNoTracking()
            .Select(u => u.Id)
            .ToListAsync(ct);

        return ids
            .Select(WaiterPhotoStore.KeyFor)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}

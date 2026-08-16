using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Media;

namespace RestaurantPos.Web.Services.Settings;

/// <summary>
/// The company logo. Register this alongside MenuImageReferenceSource — without it the first
/// media sweep after a logo is uploaded deletes the logo, which is the exact failure this
/// interface exists to prevent.
/// </summary>
public sealed class SettingsImageReferenceSource(IDbContextFactory<AppDbContext> factory) : IImageReferenceSource
{
    public async Task<IReadOnlyCollection<string>> GetReferencedKeysAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.LogoPath != null)
            .Select(s => s.LogoPath!)
            .ToListAsync(ct);
    }
}
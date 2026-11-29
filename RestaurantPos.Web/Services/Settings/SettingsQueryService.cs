using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Settings;

/// <summary>
/// The settings row as the page reads it. A projection like every other read model here, even
/// though there is only ever one row.
/// </summary>
public sealed record RestaurantSettingsRow(
    string RestaurantName,
    string? Address,
    string? Phone,
    string? LogoPath,
    ChargeType ServiceChargeType,
    decimal? ServiceChargeRate,
    int? ServiceChargeAmountPaisa,
    ChargeType TaxType,
    decimal? TaxRate,
    int? TaxAmountPaisa,
    DateTime? UpdatedAtUtc,
    bool WaitersCanSignIn);

public sealed class SettingsQueryService(IDbContextFactory<AppDbContext> factory)
{
    /// <summary>
    /// Seeded at installation alongside business day 1, so this never returns null in a working
    /// install. It stays nullable anyway: a hand-edited database should surface as a clear
    /// message rather than a null reference on the page.
    /// </summary>
    public async Task<RestaurantSettingsRow?> GetAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => new RestaurantSettingsRow(
                s.RestaurantName,
                s.Address,
                s.Phone,
                s.LogoPath,
                s.ServiceChargeType,
                s.ServiceChargeRate,
                s.ServiceChargeAmountPaisa,
                s.TaxType,
                s.TaxRate,
                s.TaxAmountPaisa,
                s.UpdatedAtUtc,
                s.WaitersCanSignIn))
            .FirstOrDefaultAsync(ct);
    }
}
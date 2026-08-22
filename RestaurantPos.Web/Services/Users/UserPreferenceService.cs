using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Users;

/// <summary>
/// The signed-in person's own settings.
///
/// Read per page load rather than cached or put on a claim. It is one indexed lookup by primary
/// key on a LAN database, twice a shift — and a claim would mean re-issuing the auth cookie
/// every time someone flipped a toggle, which is real work for no gain at this scale.
/// </summary>
public sealed class UserPreferenceService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    ILogger<UserPreferenceService> logger)
{
    /// <summary>
    /// Falls back to English on a missing row, a signed-out caller, or a failed read. Every
    /// menu item has an English name; not every one has an Urdu name, so English is the answer
    /// that always renders something.
    /// </summary>
    public async Task<DisplayLanguage> GetMenuLanguageAsync(CancellationToken ct = default)
    {
        var (userId, _) = await currentUser.GetAsync();

        if (userId is null) return DisplayLanguage.English;

        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);

            var row = await db.Set<UserPreference>().AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == userId, ct);

            return row?.MenuLanguage ?? DisplayLanguage.English;
        }
        catch (Exception ex)
        {
            // A preference is not worth failing a page over.
            logger.LogError(ex, "Failed to read menu language for {UserId}", userId);
            return DisplayLanguage.English;
        }
    }

    /// <summary>
    /// Upserts. Someone who has never touched a setting has no row at all, so the first change
    /// creates one.
    /// </summary>
    public async Task<OperationResult> SetMenuLanguageAsync(
        DisplayLanguage language, CancellationToken ct = default)
    {
        var (userId, _) = await currentUser.GetAsync();

        if (userId is null) return OperationResult.Fail("Forbidden", "You're not signed in.");

        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);

            var row = await db.Set<UserPreference>().FirstOrDefaultAsync(p => p.UserId == userId, ct);

            if (row is null)
            {
                db.Set<UserPreference>().Add(new UserPreference
                {
                    UserId = userId,
                    MenuLanguage = language,
                    UpdatedAtUtc = DateTime.UtcNow
                });
            }
            else
            {
                if (row.MenuLanguage == language) return OperationResult.Success;

                row.MenuLanguage = language;
                row.UpdatedAtUtc = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(ct);

            return OperationResult.Success;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to save menu language for {UserId}", userId);
            return OperationResult.Fail("SaveFailed", "Couldn't save that. Try again.");
        }
    }
}
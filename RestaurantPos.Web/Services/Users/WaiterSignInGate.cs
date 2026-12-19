using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Web.Services.Users;

/// <summary>
/// The owner's "Waiters can sign in" switch, held in memory.
///
/// A singleton for two reasons. The cookie check reads it on every request, so it must not touch
/// the database; and turning it off has to reach every waiter's circuit at once, which only a
/// shared object can do — the same reason <c>OrderNotifier</c> is a singleton.
///
/// Subscribers to <see cref="WaiterSignInDisabled"/> must unsubscribe when disposed. Handlers run
/// on the thread of whoever saved the setting.
/// </summary>
public sealed class WaiterSignInGate(
    IDbContextFactory<AppDbContext> factory,
    ILogger<WaiterSignInGate> logger)
{
    // True until loaded: matching the column default means a failed load changes nothing for
    // a restaurant that has never touched the switch.
    private volatile bool _waitersCanSignIn = true;

    public bool WaitersCanSignIn => _waitersCanSignIn;

    /// <summary>Raised when the owner turns waiter sign-in off. Live waiter sessions end on it.</summary>
    public event Action? WaiterSignInDisabled;

    /// <summary>Call once at startup, after the migration. Safe to call again at any time.</summary>
    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var allowed = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => (bool?)s.WaitersCanSignIn)
            .FirstOrDefaultAsync(ct);

        _waitersCanSignIn = allowed ?? true;
    }

    /// <summary>Called by the settings service after the row has been saved.</summary>
    public void Set(bool waitersCanSignIn)
    {
        var wasAllowed = _waitersCanSignIn;
        _waitersCanSignIn = waitersCanSignIn;

        if (!wasAllowed || waitersCanSignIn) return;

        logger.LogInformation("Waiter sign-in turned off; signing out waiters.");

        // Raised even if a subscriber throws, so one broken circuit can't keep the rest signed in.
        foreach (var handler in WaiterSignInDisabled?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A circuit failed to handle waiter sign-out");
            }
        }
    }
}

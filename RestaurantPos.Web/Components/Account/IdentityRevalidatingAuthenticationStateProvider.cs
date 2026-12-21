using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using RestaurantPos.Data.Identity;
using RestaurantPos.Web.Services.Users;

namespace RestaurantPos.Web.Components.Account;

// This is a server-side AuthenticationStateProvider that revalidates the security stamp for the connected user
// every minute an interactive circuit is connected.
internal sealed class IdentityRevalidatingAuthenticationStateProvider
    : RevalidatingServerAuthenticationStateProvider
{
    private readonly IServiceScopeFactory scopeFactory;
    private readonly IOptions<IdentityOptions> options;
    private readonly WaiterSignInGate waiterSignIn;

    public IdentityRevalidatingAuthenticationStateProvider(
        ILoggerFactory loggerFactory,
        IServiceScopeFactory scopeFactory,
        IOptions<IdentityOptions> options,
        WaiterSignInGate waiterSignIn)
        : base(loggerFactory)
    {
        this.scopeFactory = scopeFactory;
        this.options = options;
        this.waiterSignIn = waiterSignIn;

        // One provider per circuit, so this is how turning waiter sign-in off reaches every
        // waiter's phone now rather than at the next periodic pass.
        waiterSignIn.WaiterSignInDisabled += OnWaiterSignInDisabled;
    }

    // An open page sends no requests, so this pass is the only thing that ends its session after a
    // reset or a deactivation. One small user lookup per open device per minute. Keep it in step
    // with SecurityStampValidatorOptions.ValidationInterval in Program.cs, which covers requests.
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState, CancellationToken cancellationToken)
    {
        // Backstop for a circuit that missed the event.
        if (!waiterSignIn.WaitersCanSignIn && WaiterSignInCookieCheck.IsWaiterOnly(authenticationState.User))
        {
            return false;
        }

        // Get the user manager from a new scope to ensure it fetches fresh data
        await using var scope = scopeFactory.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await ValidateSecurityStampAsync(userManager, authenticationState.User);
    }

    private async Task<bool> ValidateSecurityStampAsync(UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var user = await userManager.GetUserAsync(principal);

        // Deactivating changes the stamp too. Checked anyway, so an account switched off by any
        // other route still loses its session.
        if (user is null || !user.IsActive)
        {
            return false;
        }
        else if (!userManager.SupportsUserSecurityStamp)
        {
            return true;
        }
        else
        {
            var principalStamp = principal.FindFirstValue(options.Value.ClaimsIdentity.SecurityStampClaimType);
            var userStamp = await userManager.GetSecurityStampAsync(user);
            return principalStamp == userStamp;
        }
    }

    // Raised on the owner's thread. Signing the circuit out is the same thing the base class does
    // when revalidation fails: the router then sends this browser to sign in, and the cookie
    // check refuses the cookie on that request.
    private async void OnWaiterSignInDisabled()
    {
        try
        {
            var state = await GetAuthenticationStateAsync();

            if (!WaiterSignInCookieCheck.IsWaiterOnly(state.User)) return;

            SetAuthenticationState(Task.FromResult(
                new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()))));
        }
        catch
        {
            // A circuit that is already gone has nothing left to sign out. The cookie check and
            // the periodic pass still cover anything this misses.
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            waiterSignIn.WaiterSignInDisabled -= OnWaiterSignInDisabled;
        }

        base.Dispose(disposing);
    }
}

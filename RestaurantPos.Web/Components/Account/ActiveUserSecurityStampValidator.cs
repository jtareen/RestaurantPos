using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Web.Components.Account;

/// <summary>
/// Identity's cookie stamp check, refusing a deactivated account as well as a changed stamp.
///
/// Deactivating changes the stamp already; this covers any route that switches an account off
/// without doing so. It runs only when the stamp check itself runs (see ValidationInterval in
/// Program.cs) and reuses the user that check loaded, so it adds no query.
/// </summary>
public sealed class ActiveUserSecurityStampValidator(
    IOptions<SecurityStampValidatorOptions> options,
    SignInManager<ApplicationUser> signInManager,
    ILoggerFactory logger)
    : SecurityStampValidator<ApplicationUser>(options, signInManager, logger)
{
    protected override async Task<ApplicationUser?> VerifySecurityStamp(ClaimsPrincipal? principal)
    {
        var user = await base.VerifySecurityStamp(principal);

        // Null is how the base class says "reject": the cookie is refused and the user signed out.
        return user is { IsActive: true } ? user : null;
    }
}

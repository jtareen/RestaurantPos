using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using RestaurantPos.Data.Identity;
using RestaurantPos.Web.Services.Users;

namespace RestaurantPos.Web.Components.Account;

/// <summary>
/// Refuses a waiter's sign-in cookie while the owner has waiter sign-in turned off.
///
/// Hooked onto the cookie's own OnValidatePrincipal rather than added as middleware, so it runs
/// exactly where authentication decides who the request belongs to. It wraps Identity's
/// security-stamp check instead of replacing it: that check is what makes a PIN reset or a
/// deactivation end a session.
///
/// Reads the in-memory switch, so this costs nothing per request.
/// </summary>
public static class WaiterSignInCookieCheck
{
    public static void Apply(CookieAuthenticationOptions options)
    {
        options.Events ??= new CookieAuthenticationEvents();

        var inner = options.Events.OnValidatePrincipal;

        options.Events.OnValidatePrincipal = async context =>
        {
            await inner(context);

            // Already rejected by the stamp check, or not a waiter: nothing more to decide.
            if (context.Principal is not { } principal || !IsWaiterOnly(principal)) return;

            var gate = context.HttpContext.RequestServices.GetRequiredService<WaiterSignInGate>();
            if (gate.WaitersCanSignIn) return;

            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        };
    }

    /// <summary>
    /// The switch is about waiters only. An account that is also an owner or a manager signs in
    /// on the password page and is never affected.
    /// </summary>
    public static bool IsWaiterOnly(ClaimsPrincipal user) =>
        user.IsInRole(Roles.Waiter) && !user.IsInRole(Roles.Owner) && !user.IsInRole(Roles.Manager);
}

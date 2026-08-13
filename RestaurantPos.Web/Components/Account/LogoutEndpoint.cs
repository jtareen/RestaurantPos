using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Web.Components.Account;

/// <summary>
/// Sign-out as a plain POST endpoint rather than a Razor component.
///
/// SignOutAsync works by writing Set-Cookie headers onto the response. Those
/// can only be written before the response body starts. A Razor component
/// runs during rendering, by which point the response may already be
/// streaming — so the cookie deletion is silently dropped while the redirect
/// still happens. The result is a page that navigates to the login screen
/// with the auth cookie intact.
///
/// A minimal API endpoint runs before any rendering, so the header always
/// lands. This is also what the ASP.NET Core Identity template does.
/// </summary>
public static class LogoutEndpoint
{
    public static IEndpointConventionBuilder MapLogoutEndpoint(this IEndpointRouteBuilder endpoints)
    {
        return endpoints.MapPost("/Account/Logout", async (
            ClaimsPrincipal user,
            SignInManager<ApplicationUser> signInManager) =>
        {
            // Read the role before signing out — afterwards the principal on
            // this request is still populated, but reading first is clearer.
            var isWaiter = user.IsInRole("Waiter") && !user.IsInRole("Owner");

            await signInManager.SignOutAsync();

            // LocalRedirect refuses absolute URLs, so a crafted ReturnUrl
            // can't bounce someone off-site straight after sign-out.
            return TypedResults.LocalRedirect(
                isWaiter ? "~/Account/Login/Waiter" : "~/Account/Login");
        });
    }
}
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using RestaurantPos.Data.Identity;
using RestaurantPos.Web.Services;

namespace RestaurantPos.Web.Components.Account;

/// <summary>
/// Profile and password changes as POST endpoints rather than components.
///
/// Both rotate the user's security stamp, which invalidates the auth cookie.
/// Reissuing it means writing Set-Cookie, which only works before the response
/// body starts — so this cannot happen inside an interactive circuit. An
/// endpoint runs before any rendering, so the header always lands.
/// </summary>
public static class AccountEndpoints
{
    public static IEndpointConventionBuilder MapAccountEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/Account").RequireAuthorization(
    policy => policy.RequireRole("Owner"));

        group.MapPost("/Profile", async (
            ClaimsPrincipal principal,
            UserManager<ApplicationUser> users,
            SignInManager<ApplicationUser> signIn,
            UserAdminService admin,
            [FromForm] string displayName,
            [FromForm] string userName,
            [FromForm] string? returnUrl) =>
        {
            var user = await users.GetUserAsync(principal);

            if (user is null)
            {
                return Back(returnUrl, error: "Your session has expired. Sign in again.");
            }

            var result = await admin.UpdateOwnProfileAsync(user.Id, displayName, userName);

            if (!result.Succeeded)
            {
                return Back(returnUrl,
                    error: string.Join(" ", result.Errors.Select(e => e.Description)));
            }

            await signIn.RefreshSignInAsync(user);

            return Back(returnUrl, status: "Profile updated.");
        });

        group.MapPost("/Password", async (
            ClaimsPrincipal principal,
            UserManager<ApplicationUser> users,
            SignInManager<ApplicationUser> signIn,
            [FromForm] string oldPassword,
            [FromForm] string newPassword,
            [FromForm] string confirmPassword,
            [FromForm] string? returnUrl) =>
        {
            if (newPassword != confirmPassword)
            {
                return Back(returnUrl, error: "The two passwords don't match.");
            }

            var user = await users.GetUserAsync(principal);

            if (user is null)
            {
                return Back(returnUrl, error: "Your session has expired. Sign in again.");
            }

            var result = await users.ChangePasswordAsync(user, oldPassword, newPassword);

            if (!result.Succeeded)
            {
                return Back(returnUrl,
                    error: string.Join(" ", result.Errors.Select(e => e.Description)));
            }

            await signIn.RefreshSignInAsync(user);

            return Back(returnUrl, status: "Password changed.");
        });

        return group;
    }

    // Returns to wherever the dialog was opened from, carrying the outcome in
    // the query string so the layout can raise a snackbar once it's live.
    private static IResult Back(string? returnUrl, string? status = null, string? error = null)
    {
        // Anything not a relative path is discarded — a crafted returnUrl
        // must not be able to bounce the owner off-site after a credential
        // change.
        var path = !string.IsNullOrWhiteSpace(returnUrl)
                   && Uri.IsWellFormedUriString(returnUrl, UriKind.Relative)
            ? returnUrl
            : "/";

        var separator = path.Contains('?') ? '&' : '?';

        var query = status is not null
            ? $"accountStatus={Uri.EscapeDataString(status)}"
            : $"accountError={Uri.EscapeDataString(error ?? "Something went wrong.")}";

        return TypedResults.LocalRedirect($"~{path}{separator}{query}");
    }
}
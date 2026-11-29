using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace RestaurantPos.Web.Services.Common;

public class CurrentUser(AuthenticationStateProvider auth)
{
    public async Task<(string? Id, bool IsOwner)> GetAsync()
    {
        var user = (await auth.GetAuthenticationStateAsync()).User;
        return (user.FindFirst(ClaimTypes.NameIdentifier)?.Value,
                user.IsInRole("Owner"));
    }

    /// <summary>
    /// A manager runs the till without the owner's money-out powers. Kept apart from
    /// <see cref="GetAsync"/> so every existing owner/waiter gate reads exactly as before.
    /// </summary>
    public async Task<bool> IsManagerAsync()
    {
        var user = (await auth.GetAuthenticationStateAsync()).User;
        return user.IsInRole("Manager") && !user.IsInRole("Owner");
    }
}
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
}
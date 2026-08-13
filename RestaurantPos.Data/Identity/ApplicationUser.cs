using Microsoft.AspNetCore.Identity;

namespace RestaurantPos.Data.Identity;

public class ApplicationUser : IdentityUser
{
    public string DisplayName { get; set; } = "";

    /// <summary>Short code a waiter taps on the phone login screen, e.g. "ALI".</summary>
    public string? WaiterCode { get; set; }

    /// <summary>Hashed 4-digit PIN. Never store the PIN itself.</summary>
    public string? PinHash { get; set; }

    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
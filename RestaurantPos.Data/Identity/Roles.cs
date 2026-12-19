namespace RestaurantPos.Data.Identity;

/// <summary>
/// Role names. Referenced by the seeder and by [Authorize(Roles = ...)] so the
/// strings never drift apart.
/// </summary>
public static class Roles
{
    public const string Owner = "Owner";
    public const string Waiter = "Waiter";
    public const string Manager = "Manager";

    public static readonly string[] All = [Owner, Waiter, Manager];
}
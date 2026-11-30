namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// The waiter last picked in the waiter picker, so a run of orders for one waiter takes a single
/// Enter each. Scoped, so it lives as long as this browser's circuit: a refresh or sign-out
/// forgets it, which is fine for a convenience.
/// </summary>
public sealed class WaiterPickMemory
{
    /// <summary>False until the first pick. Until then the picker highlights Counter.</summary>
    public bool HasPick { get; private set; }

    /// <summary>The last pick. Null means Counter.</summary>
    public string? LastWaiterUserId { get; private set; }

    public void Remember(string? waiterUserId)
    {
        HasPick = true;
        LastWaiterUserId = waiterUserId;
    }
}

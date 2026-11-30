namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// The one rule for whose name an order carries on the KOT, the bill and in order history.
/// Kept in one place so the paper and the screen can never disagree about who served a table.
/// </summary>
public static class OrderWaiterName
{
    /// <param name="assignedName">The assigned waiter's name, or null when nobody is assigned.</param>
    /// <param name="creatorName">Whoever created the order.</param>
    /// <param name="assignOn">RestaurantSettings.AssignWaiterToOrders, read now.</param>
    public static string For(string? assignedName, string creatorName, bool assignOn)
    {
        if (assignedName is not null) return assignedName;

        // With assignment off this is exactly what printed before the feature existed. With it
        // on, an unassigned order is a counter order, and naming the creator says which counter:
        // a restaurant can run two, with a manager on each.
        return assignOn ? $"Counter: {creatorName}" : creatorName;
    }
}

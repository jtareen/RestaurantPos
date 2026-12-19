using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// The one rule for whose name an order carries on the KOT, the bill and in order history.
/// Kept in one place so the paper and the screen can never disagree about who served a table.
/// </summary>
public static class OrderWaiterName
{
    /// <param name="assignedName">The assigned waiter's name, or null when nobody is assigned.</param>
    /// <param name="creatorName">Whoever created the order.</param>
    /// <param name="creatorIsWaiter">The creator holds the Waiter role.</param>
    /// <param name="assignOn">RestaurantSettings.AssignWaiterToOrders, read now.</param>
    public static string For(string? assignedName, string creatorName, bool creatorIsWaiter, bool assignOn)
    {
        if (assignedName is not null) return assignedName;

        // With assignment off this is exactly what printed before the feature existed.
        if (!assignOn) return creatorName;

        // A waiter's own order is theirs even when nothing was stored: it may have been taken
        // on their pad before the owner turned assignment on.
        if (creatorIsWaiter) return creatorName;

        // Otherwise it is a counter order, and naming the creator says which counter: a
        // restaurant can run two, with a manager on each.
        return $"Counter: {creatorName}";
    }

    /// <summary>
    /// Who <see cref="For"/> names, as a user rather than a name: the waiter or counter that
    /// answers for the order's money. Used by waiter settlement and the day report's waiter
    /// figures. The two methods must stay in step: change a branch in one and change it in the
    /// other, or the settlement page will group orders under a different name from the one on
    /// their KOT and bill.
    /// </summary>
    public static SettlementGroupKey GroupKeyFor(
        string? assignedId, string creatorId, bool creatorIsWaiter, bool assignOn)
    {
        if (assignedId is not null) return new(assignedId, false);

        if (!assignOn || creatorIsWaiter) return new(creatorId, false);

        return new(creatorId, true);
    }

    /// <summary>
    /// Which of these users hold the Waiter role. Deactivated waiters count too: their old orders
    /// stay theirs.
    /// </summary>
    public static async Task<HashSet<string>> WaiterIdsAsync(
        AppDbContext db, IEnumerable<string> userIds, CancellationToken ct = default)
    {
        var ids = userIds.Distinct().ToList();

        if (ids.Count == 0) return [];

        var waiters = await (
                from userRole in db.UserRoles.AsNoTracking()
                join role in db.Roles on userRole.RoleId equals role.Id
                where role.Name == Roles.Waiter && ids.Contains(userRole.UserId)
                select userRole.UserId)
            .ToListAsync(ct);

        return waiters.ToHashSet();
    }
}

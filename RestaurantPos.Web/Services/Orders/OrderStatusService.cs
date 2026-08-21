using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Printing;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// Every status change an order can undergo.
///
/// <code>
/// pending -> preparing -> ready -> served -> completed
///    |           |          |         |
///    +-----------+----------+---------+-> cancelled      completed -> voided
/// </code>
///
/// Authority is split on one principle: **service decisions belong to whoever is standing at the
/// table; money decisions belong to the owner.** So a waiter may cancel through <c>ready</c>,
/// because that is the customer changing their mind — but not at <c>served</c>, where the food
/// was delivered and payment is being waived.
/// </summary>
public sealed class OrderStatusService(
    IDbContextFactory<AppDbContext> factory,
    OrderPrintService printing,
    CurrentUser currentUser,
    ILogger<OrderStatusService> logger)
{
    /// <summary>The one definition of "live", shared with every gate in the app.</summary>
    public static bool IsLive(OrderStatus status) =>
        status is not (OrderStatus.Completed or OrderStatus.Cancelled);

    /// <summary>
    /// Confirms the order and sends it to the kitchen. Owner only.
    ///
    /// The status commits first and the KOT prints afterwards: if the kitchen printer is off,
    /// the order is still correctly in <c>preparing</c> and the reprint button works.
    /// </summary>
    public async Task<(OperationResult Result, PrintResult Print)> ConfirmAsync(
        int orderId, CancellationToken ct = default)
    {
        var move = await TransitionAsync(
            orderId,
            from: [OrderStatus.Pending],
            to: OrderStatus.Preparing,
            ownerOnly: true,
            stamp: (o, now) => o.ConfirmedAtUtc = now,
            ct);

        if (!move.Succeeded) return (move, PrintResult.Ok());

        var kot = await printing.PrintKotAsync(orderId, ct);

        return (OperationResult.Success, kot.Print);
    }

    /// <summary>
    /// Prints whatever the kitchen has not seen yet, without changing status.
    ///
    /// This is the action behind the "new items" badge: an order past confirmation that still
    /// holds unprinted lines has been added to, and only those lines print.
    /// </summary>
    public async Task<(OperationResult Result, KotOutcome Kot)> PrintNewItemsAsync(
        int orderId, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return (OperationResult.Fail("Forbidden", "Only the owner can send items to the kitchen."),
                new KotOutcome(false, 0, 0, PrintResult.Ok()));
        }

        var kot = await printing.PrintKotAsync(orderId, ct);

        return (OperationResult.Success, kot);
    }

    /// <summary>Owner only. Notifies the waiter who took the order.</summary>
    public Task<OperationResult> MarkReadyAsync(int orderId, CancellationToken ct = default) =>
        TransitionAsync(
            orderId,
            from: [OrderStatus.Preparing],
            to: OrderStatus.Ready,
            ownerOnly: true,
            stamp: (o, now) => o.ReadyAtUtc = now,
            ct);

    /// <summary>
    /// Waiter or owner — the waiter is the one who carried the plates, so they mark it served
    /// from their own list.
    /// </summary>
    public Task<OperationResult> MarkServedAsync(int orderId, CancellationToken ct = default) =>
        TransitionAsync(
            orderId,
            from: [OrderStatus.Ready],
            to: OrderStatus.Served,
            ownerOnly: false,
            stamp: (o, now) => o.ServedAtUtc = now,
            ct);

    /// <summary>
    /// Payment received. Owner only, and it freezes the order — after this only voiding remains.
    ///
    /// Allowed from <c>ready</c> as well as <c>served</c>: at a take-away counter the customer
    /// pays when the food is handed over, and forcing a pointless "served" tap first would just
    /// train people to tap through screens.
    /// </summary>
    public async Task<(OperationResult Result, PrintResult Print)> CompleteAsync(
        int orderId, CancellationToken ct = default)
    {
        var move = await TransitionAsync(
            orderId,
            from: [OrderStatus.Ready, OrderStatus.Served],
            to: OrderStatus.Completed,
            ownerOnly: true,
            stamp: (o, now) => o.CompletedAtUtc = now,
            ct,
            guard: order => order.Items.Any(l => !l.IsVoided)
                ? null
                : OperationResult.Fail("Empty", "There's nothing left on this order to pay for."));

        if (!move.Succeeded) return (move, PrintResult.Ok());

        var print = await printing.PrintBillAsync(orderId, isProforma: false, ct: ct);

        return (OperationResult.Success, print);
    }

    /// <summary>
    /// Cancels a live order. No money ever changed hands, so it is excluded from every sales
    /// total and the table is freed immediately.
    ///
    /// A cancellation KOT prints whenever the kitchen has already seen the order — at
    /// <c>preparing</c> and <c>ready</c> the food is being made, and the cook has to be told to
    /// stop. At <c>served</c> nothing prints: the food is already on the table.
    /// </summary>
    public async Task<(OperationResult Result, PrintResult Print)> CancelAsync(
        int orderId, string? reason, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null) return (OperationResult.Fail("Forbidden", "You're not signed in."), PrintResult.Ok());

        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>()
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null)
        {
            return (OperationResult.Fail("NotFound", "That order no longer exists."), PrintResult.Ok());
        }

        if (!IsLive(order.Status))
        {
            return (OperationResult.Fail(
                "NotLive",
                order.Status == OrderStatus.Completed
                    ? "That order is paid. Void it instead."
                    : "That order is already cancelled."),
                PrintResult.Ok());
        }

        if (!isOwner)
        {
            if (order.TakenByUserId != userId)
            {
                return (OperationResult.Fail("Forbidden", "That's another waiter's order."), PrintResult.Ok());
            }

            // Cancelling at served means food was delivered and payment is being waived. That is
            // a money decision, not a service one.
            if (order.Status == OrderStatus.Served)
            {
                return (OperationResult.Fail(
                    "OwnerOnly", "The food is already on the table — ask the owner to cancel this."),
                    PrintResult.Ok());
            }
        }

        var kitchenSawIt = order.Status is OrderStatus.Preparing or OrderStatus.Ready
            && order.Items.Any(l => l.KotPrintedAtUtc is not null && !l.IsVoided);

        var now = DateTime.UtcNow;

        order.Status = OrderStatus.Cancelled;
        order.CancelledAtUtc = now;
        order.CancelledByUserId = userId;
        order.CancelReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

        await db.SaveChangesAsync(ct);

        // Stock already deducted at KOT print stays deducted — the food was made and wasted,
        // which is exactly what the KOT boundary is there to encode. No inventory logic needed.

        var print = kitchenSawIt
            ? await printing.PrintOrderCancellationAsync(orderId, ct)
            : PrintResult.Ok();

        return (OperationResult.Success, print);
    }

    /// <summary>
    /// Reverses a completed sale. Owner only, and with no time limit at all — closed days are
    /// not sealed, and a sale from any past day can be voided at any time.
    ///
    /// The void is recorded against the currently open day in <c>VoidedBusinessDayId</c>, but the
    /// sale itself drops out of *its own* day's total. That restatement is safe because reports
    /// are live queries, not stored snapshots: nothing is being rewritten, a query simply
    /// returns a different number next time it runs.
    /// </summary>
    public async Task<OperationResult> VoidAsync(
        int orderId, string? reason, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can void a sale.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>().FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null) return OperationResult.Fail("NotFound", "That order no longer exists.");

        if (order.Status != OrderStatus.Completed)
        {
            return OperationResult.Fail("NotCompleted", "Only a paid order can be voided.");
        }

        if (order.IsVoided) return OperationResult.Fail("AlreadyVoided", "That sale is already voided.");

        var day = await db.Set<BusinessDay>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Status == BusinessDayStatus.Open, ct);

        if (day is null)
        {
            return OperationResult.Fail("NoOpenDay", "No business day is open.");
        }

        order.IsVoided = true;
        order.VoidedAtUtc = DateTime.UtcNow;
        order.VoidedByUserId = userId;
        order.VoidedBusinessDayId = day.Id;
        order.VoidReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

        await db.SaveChangesAsync(ct);

        logger.LogInformation(
            "Order {OrderNum} voided by {UserId} on day {DayId}", order.OrderNum, userId, day.Id);

        return OperationResult.Success;
    }

    // ---- shared transition ----

    private async Task<OperationResult> TransitionAsync(
        int orderId,
        OrderStatus[] from,
        OrderStatus to,
        bool ownerOnly,
        Action<CustomerOrder, DateTime> stamp,
        CancellationToken ct,
        Func<CustomerOrder, OperationResult?>? guard = null)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null) return OperationResult.Fail("Forbidden", "You're not signed in.");

        if (ownerOnly && !isOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can do that.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>()
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null) return OperationResult.Fail("NotFound", "That order no longer exists.");

        if (!isOwner && order.TakenByUserId != userId)
        {
            return OperationResult.Fail("Forbidden", "That's another waiter's order.");
        }

        // Idempotent: two taps on a slow connection should not read as an error.
        if (order.Status == to) return OperationResult.Success;

        if (!from.Contains(order.Status))
        {
            return OperationResult.Fail(
                "BadTransition", $"That order is {order.Status.ToString().ToLowerInvariant()} — refresh and try again.");
        }

        if (guard?.Invoke(order) is { } refusal) return refusal;

        order.Status = to;
        stamp(order, DateTime.UtcNow);

        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }
}
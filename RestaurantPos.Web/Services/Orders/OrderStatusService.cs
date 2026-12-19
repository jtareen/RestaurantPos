using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Inventory;
using RestaurantPos.Web.Services.Printing;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// Every status change an order can undergo.
///
/// <code>
/// pending -> in_progress[stage 1 -> 2 -> ... -> n] -> completed
///    |            |
///    +------------+--------------------------------> cancelled    completed -> voided
/// </code>
///
/// Confirming is the only transition with side effects: it prints the KOT and deducts stock.
/// Advancing between stages afterwards changes a status column and nothing else — no printing,
/// no stock, no money. That is precisely what makes an arbitrary, owner-defined number of stages
/// safe to allow.
///
/// Authority is split on one principle: service decisions belong to whoever is standing at the
/// table; money decisions belong to the owner. Which stages a waiter may advance is now data
/// (<c>OrderStage.WaitersMayAdvance</c>) rather than a hard-coded rule, because a restaurant
/// that renames its stages would otherwise silently lose it.
/// </summary>
public sealed class OrderStatusService(
    IDbContextFactory<AppDbContext> factory,
    OrderPrintService printing,
    OrderStageService stages,
    SaleDeductionService deductions,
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
    /// <param name="assignedWaiterUserId">
    /// The waiter picked at the till, or null for the counter. Stored together with the
    /// transition, so the first KOT already carries the name. Never replaces a waiter the order
    /// already has: a waiter's own order from their pad stays theirs.
    /// </param>
    public async Task<(OperationResult Result, KotOutcome Kot)> ConfirmAsync(
        int orderId, string? assignedWaiterUserId = null, CancellationToken ct = default)
    {
        var first = await stages.FirstAsync(ct);

        if (first is null)
        {
            return (OperationResult.Fail(
                "NoStages", "No workflow stages are set up. Add one in Settings first."),
                new KotOutcome(false, 0, 0, 0, PrintResult.Ok()));
        }

        if (assignedWaiterUserId is not null)
        {
            var check = await CheckWaiterAsync(assignedWaiterUserId, ct);

            if (!check.Succeeded) return (check, new KotOutcome(false, 0, 0, 0, PrintResult.Ok()));
        }

        var creatorWaiterId = await CreatorWaiterAsync(orderId, ct);

        var move = await TransitionAsync(
            orderId,
            from: [OrderStatus.Pending],
            to: OrderStatus.InProgress,
            ownerOnly: true,
            stamp: (o, now) =>
            {
                o.ConfirmedAtUtc = now;
                o.OrderStageId = first.Id;
                o.StageEnteredAtUtc = now;
                o.AssignedWaiterUserId ??= creatorWaiterId ?? assignedWaiterUserId;
            },
            ct,
            managerAllowed: true);

        if (!move.Succeeded) return (move, new KotOutcome(false, 0, 0, 0, PrintResult.Ok()));

        var kot = await printing.PrintKotAsync(orderId, ct);

        return (OperationResult.Success, kot);
    }

    /// <summary>
    /// A waiter is only accepted while assignment is on, so with it off the column is never
    /// written and every ticket prints as it always has.
    /// </summary>
    private async Task<OperationResult> CheckWaiterAsync(string waiterUserId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        if (!assignOn)
        {
            return OperationResult.Fail(
                "AssignOff", "Waiter assignment was just turned off. Send it again.");
        }

        return await OrderAdminService.IsAssignableWaiterAsync(db, waiterUserId, ct)
            ? OperationResult.Success
            : OperationResult.Fail("WaiterInvalid", "That waiter isn't available. Pick another.");
    }

    /// <summary>
    /// The creator, when assignment is on and a waiter took this order on their pad but nothing
    /// was stored, because it was taken before the owner turned assignment on. Stored at confirm
    /// so the order carries a real link to its waiter, not only a name worked out at print time.
    /// </summary>
    private async Task<string?> CreatorWaiterAsync(int orderId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        if (!assignOn) return null;

        var creatorId = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Id == orderId && o.AssignedWaiterUserId == null)
            .Select(o => o.TakenByUserId)
            .FirstOrDefaultAsync(ct);

        if (creatorId is null) return null;

        return (await OrderWaiterName.WaiterIdsAsync(db, [creatorId], ct)).Contains(creatorId)
            ? creatorId
            : null;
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

        if (userId is null || (!isOwner && !await currentUser.IsManagerAsync()))
        {
            return (OperationResult.Fail("Forbidden", "Only the owner can send items to the kitchen."),
                new KotOutcome(false, 0, 0, 0, PrintResult.Ok()));
        }

        var kot = await printing.PrintKotAsync(orderId, ct);

        return (OperationResult.Success, kot);
    }

    /// <summary>
    /// Prints a batch again for just the kitchens whose ticket failed. The same people who may
    /// send items to the kitchen may retry them.
    /// </summary>
    public async Task<(OperationResult Result, KotOutcome Kot)> RetryKotAsync(
        int orderId, int batchNo, IReadOnlyCollection<int?> kitchens, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || (!isOwner && !await currentUser.IsManagerAsync()))
        {
            return (OperationResult.Fail("Forbidden", "Only the owner can send items to the kitchen."),
                new KotOutcome(false, 0, 0, 0, PrintResult.Ok()));
        }

        var kot = await printing.RetryKotAsync(orderId, batchNo, kitchens, ct);

        return (OperationResult.Success, kot);
    }

    /// <summary>
    /// Prints earlier batches again, marked DUPLICATE. The same people who may send items to the
    /// kitchen may reprint them, and only while the order is live: a closed order has nothing
    /// left for the kitchen to make.
    /// </summary>
    /// <param name="batchNo">One batch, or null for every batch, oldest first.</param>
    /// <param name="kitchens">Only these kitchens (null is the default kitchen), or null for all.</param>
    public async Task<(OperationResult Result, PrintResult Print)> ReprintKotAsync(
        int orderId, int? batchNo, IReadOnlyCollection<int?>? kitchens, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || (!isOwner && !await currentUser.IsManagerAsync()))
        {
            return (OperationResult.Fail("Forbidden", "Only the owner can reprint a KOT."), PrintResult.Ok());
        }

        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            var status = await db.Set<CustomerOrder>().AsNoTracking()
                .Where(o => o.Id == orderId)
                .Select(o => (OrderStatus?)o.Status)
                .FirstOrDefaultAsync(ct);

            if (status is null)
            {
                return (OperationResult.Fail("NotFound", "That order no longer exists."), PrintResult.Ok());
            }

            if (!IsLive(status.Value))
            {
                return (OperationResult.Fail("Closed", "That order is closed."), PrintResult.Ok());
            }
        }

        var batches = (await printing.ListKotBatchesAsync(orderId, ct))
            .Where(b => batchNo is null || b.BatchNo == batchNo)
            .Where(b => kitchens is null || b.Kitchens.Any(k => kitchens.Contains(k.KitchenStationId)))
            .ToList();

        if (batches.Count == 0)
        {
            return (OperationResult.Fail("Empty", "There's nothing in that batch for the kitchen."),
                PrintResult.Ok());
        }

        var errors = new List<string>();

        // Every batch is tried even when one fails, as every kitchen is within a batch.
        foreach (var batch in batches)
        {
            var print = await printing.ReprintKotAsync(orderId, batch.BatchNo, kitchens, ct);

            if (!print.Succeeded)
            {
                errors.Add(batches.Count == 1
                    ? print.Error ?? "The printer didn't answer."
                    : $"Batch {batch.BatchNo}: {print.Error}");
            }
        }

        return (OperationResult.Success,
            errors.Count == 0 ? PrintResult.Ok() : PrintResult.Fail(string.Join(" ", errors)));
    }

    /// <summary>
    /// Moves the order to the next stage.
    ///
    /// Replaces MarkReadyAsync and MarkServedAsync, which named two specific steps. There is no
    /// fixed set of steps any more, so there is one verb: advance. What the button says comes
    /// from the *next* stage's name, which is why the caller gets it back.
    ///
    /// Whether a waiter may do it is read off the stage the order is leaving, not off the role
    /// alone — that is where "the owner marks ready, the waiter marks served" now lives.
    /// </summary>
    /// <returns>The stage moved into, or null when the result failed.</returns>
    public async Task<(OperationResult Result, OrderStage? Stage)> AdvanceAsync(
        int orderId, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null)
        {
            return (OperationResult.Fail("Forbidden", "You're not signed in."), null);
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>()
            .Include(o => o.OrderStage)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null) return (OperationResult.Fail("NotFound", "That order no longer exists."), null);

        if (order.Status != OrderStatus.InProgress || order.OrderStageId is null)
        {
            return (OperationResult.Fail(
                "BadTransition", "That order isn't in the workflow — refresh and try again."), null);
        }

        // A manager moves any order through the workflow, like the owner.
        if (!isOwner && !await currentUser.IsManagerAsync())
        {
            if (order.TakenByUserId != userId)
            {
                return (OperationResult.Fail("Forbidden", "That's another waiter's order."), null);
            }

            if (order.OrderStage is not { WaitersMayAdvance: true })
            {
                return (OperationResult.Fail(
                    "OwnerOnly", "Only the owner can move this one on."), null);
            }
        }

        var next = await stages.NextAfterAsync(order.OrderStageId.Value, ct);

        if (next is null)
        {
            // The end of the workflow is not a transition, it is a bill. Saying so is more use
            // than a generic refusal.
            return (OperationResult.Fail(
                "LastStage", "This is the last stage — take payment to close it."), null);
        }

        order.OrderStageId = next.Id;
        order.StageEnteredAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return (OperationResult.Success, next);
    }

    /// <summary>
    /// Payment received. Owner only, and it freezes the order — after this only voiding remains.
    ///
    /// Allowed from any stage, not only the last: at a take-away counter the customer pays when
    /// the food is handed over, and making someone tap through three stages first would only
    /// train them to tap through screens. Paying early is a decision, not a mistake.
    ///
    /// Whether the receipt prints is the owner's setting, decided here rather than in the dialog:
    /// <paramref name="printReceipt"/> only counts when the setting is Ask.
    /// </summary>
    public async Task<(OperationResult Result, PrintResult Print, bool ReceiptPrinted)> CompleteAsync(
        int orderId, bool printReceipt = true, CancellationToken ct = default)
    {
        var move = await MarkPaidAsync(orderId, ct);

        if (!move.Succeeded) return (move, PrintResult.Ok(), false);

        // Read after the payment commits, so the setting at the moment of payment wins over
        // whatever the dialog showed when it opened.
        var mode = await ReceiptPrintModeAsync(ct);

        var shouldPrint = mode switch
        {
            ReceiptPrintMode.Never => false,
            ReceiptPrintMode.Ask => printReceipt,
            _ => true
        };

        if (!shouldPrint) return (OperationResult.Success, PrintResult.Ok(), false);

        var print = await printing.PrintBillAsync(orderId, isProforma: false, ct: ct);

        return (OperationResult.Success, print, true);
    }

    /// <summary>
    /// The payment itself, without the receipt. <see cref="CompleteAsync"/> and waiter settlement
    /// both go through here, so there is one set of rules for marking an order paid; settlement
    /// only leaves out the receipt, because the customer has long gone.
    /// </summary>
    public async Task<OperationResult> MarkPaidAsync(int orderId, CancellationToken ct = default) =>
        await TransitionAsync(
            orderId,
            from: [OrderStatus.InProgress],
            to: OrderStatus.Completed,
            ownerOnly: true,
            stamp: (o, now) => o.CompletedAtUtc = now,
            ct,
            guard: order => order.Items.Any(l => !l.IsVoided)
                ? null
                : OperationResult.Fail("Empty", "There's nothing left on this order to pay for."));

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

        // Refused outright, before the waiter rules below: a manager is not a waiter, and would
        // otherwise be allowed to cancel early-stage orders they happened to take.
        if (!isOwner && await currentUser.IsManagerAsync())
        {
            return (OperationResult.Fail("Forbidden", "Only the owner can cancel an order."), PrintResult.Ok());
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>()
            .Include(o => o.Items)
            .Include(o => o.OrderStage)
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

            // The old rule read "not at served", naming a stage that may not exist any more.
            // The same judgement, expressed against data: a waiter may cancel out of the stages
            // they are trusted to move orders through, and no further. Past that the food is
            // with the customer and cancelling waives payment, which is the owner's call.
            if (order.OrderStage is not null && !order.OrderStage.WaitersMayAdvance)
            {
                return (OperationResult.Fail(
                    "OwnerOnly", "Ask the owner to cancel this one."),
                    PrintResult.Ok());
            }
        }

        // Anything past pending has been to the kitchen, so the cook has to be told to stop.
        var kitchenSawIt = order.Status == OrderStatus.InProgress
            && order.Items.Any(l => l.KotPrintedAtUtc is not null && !l.IsVoided);

        var now = DateTime.UtcNow;

        order.Status = OrderStatus.Cancelled;
        order.CancelledAtUtc = now;
        order.CancelledByUserId = userId;
        order.CancelReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

        // Cancelling a whole order is the same question as voiding each of its lines, asked once.
        // Kitchen lines keep their stock deducted — the food was made and wasted, which is what
        // the KOT boundary exists to encode. Counter lines put theirs back, because the bottle
        // was never opened.
        //
        // In a transaction with the status change: an order that is cancelled but whose drinks
        // never came back on the shelf is worse than either outcome on its own.
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        foreach (var line in order.Items.Where(l => !l.IsVoided && !l.SendsToKitchen))
        {
            // Quantity, not the billable count. Everything still on the line is coming back.
            await deductions.ReturnForVoidAsync(
                db, line, line.Quantity - line.VoidedQuantity, userId, ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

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

    // ---- helpers ----

    /// <summary>A missing settings row prints, as payment always did.</summary>
    private async Task<ReceiptPrintMode> ReceiptPrintModeAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => (ReceiptPrintMode?)s.ReceiptPrintMode)
            .FirstOrDefaultAsync(ct) ?? ReceiptPrintMode.Always;
    }

    // ---- shared transition ----

    private async Task<OperationResult> TransitionAsync(
        int orderId,
        OrderStatus[] from,
        OrderStatus to,
        bool ownerOnly,
        Action<CustomerOrder, DateTime> stamp,
        CancellationToken ct,
        Func<CustomerOrder, OperationResult?>? guard = null,
        bool managerAllowed = false)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null) return OperationResult.Fail("Forbidden", "You're not signed in.");

        // Only the transitions that opt in treat a manager like the owner. Payment does not.
        var actsAsOwner = isOwner || (managerAllowed && await currentUser.IsManagerAsync());

        if (ownerOnly && !actsAsOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can do that.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>()
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null) return OperationResult.Fail("NotFound", "That order no longer exists.");

        if (!actsAsOwner && order.TakenByUserId != userId)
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
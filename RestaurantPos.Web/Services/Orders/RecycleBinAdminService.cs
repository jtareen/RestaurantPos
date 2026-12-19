using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Inventory;
using RestaurantPos.Web.Services.Printing;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// Puts a cancelled order back where it was. The undo for a cancel, and nothing more: the
/// order returns to the status, stage, table and lines it had, as if the cancel had not happened,
/// except that who cancelled and who restored it are kept on the row.
/// </summary>
public sealed class RecycleBinAdminService(
    IDbContextFactory<AppDbContext> factory,
    OrderStageService stages,
    OrderPrintService printing,
    SaleDeductionService deductions,
    CurrentUser currentUser,
    ILogger<RecycleBinAdminService> logger)
{
    /// <summary>
    /// Restores a cancelled order from the open business day. Owner only.
    ///
    /// Whether it was pending or in the workflow is read off the row itself: cancelling never
    /// clears <c>ConfirmedAtUtc</c> or the stage, so nothing extra has to be recorded at cancel
    /// time for this to work on orders cancelled before the recycle bin existed.
    ///
    /// The kitchen ticket prints after the commit, as everywhere else: a printer that is off
    /// must not undo a restore that has already happened.
    /// </summary>
    /// <param name="printKitchenTicket">
    /// Print a RESTORED ticket for the kitchen. Only counts when the kitchen had already seen the
    /// order, because only then was it sent a CANCELLED slip that needs answering.
    /// </param>
    public async Task<(OperationResult Result, PrintResult Print)> RestoreAsync(
        int orderId, bool printKitchenTicket, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return (OperationResult.Fail("Forbidden", "Only the owner can restore an order."), PrintResult.Ok());
        }

        // Read before the transaction: it opens its own context.
        var firstStage = await stages.FirstAsync(ct);

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // FOR UPDATE, so two taps on a slow connection cannot both restore — and both take the
        // drinks out of stock again.
        var order = await db.Set<CustomerOrder>()
            .FromSql($"""
                SELECT * FROM customer_order
                WHERE id = {orderId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

        if (order is null)
        {
            return (OperationResult.Fail("NotFound", "That order no longer exists."), PrintResult.Ok());
        }

        if (order.Status != OrderStatus.Cancelled)
        {
            return (OperationResult.Fail("NotCancelled", "That order isn't cancelled any more."), PrintResult.Ok());
        }

        // Orders belong to the open day; a closed day's orders cannot come back to life without
        // landing in a day that is already reported on. This also covers everything
        // auto-cancelled at day close.
        var dayOpen = await db.Set<BusinessDay>().AsNoTracking()
            .AnyAsync(d => d.Id == order.BusinessDayId && d.Status == BusinessDayStatus.Open, ct);

        if (!dayOpen)
        {
            return (OperationResult.Fail(
                "DayClosed", "Only orders from the open business day can be restored."), PrintResult.Ok());
        }

        await db.Entry(order).Collection(o => o.Items).LoadAsync(ct);

        if (!order.Items.Any(l => !l.IsVoided))
        {
            return (OperationResult.Fail(
                "NothingToRestore", "Every item on this order was cancelled, so there's nothing to restore."),
                PrintResult.Ok());
        }

        var placement = await CheckPlacementAsync(db, order, ct);
        if (!placement.Succeeded) return (placement, PrintResult.Ok());

        var now = DateTime.UtcNow;

        if (order.ConfirmedAtUtc is null)
        {
            order.Status = OrderStatus.Pending;
        }
        else
        {
            var stageActive = order.OrderStageId is { } stageId
                && await db.Set<OrderStage>().AsNoTracking().AnyAsync(s => s.Id == stageId && s.IsActive, ct);

            if (!stageActive)
            {
                // The stage it sat in has been retired since. The start of the workflow is the
                // one place it can honestly re-enter.
                if (firstStage is null)
                {
                    return (OperationResult.Fail(
                        "NoStages", "No workflow stages are set up. Add one in Settings first."),
                        PrintResult.Ok());
                }

                order.OrderStageId = firstStage.Id;
                order.StageEnteredAtUtc = now;
            }

            order.Status = OrderStatus.InProgress;
        }

        // Copied before clearing: ck_order_cancelled_shape forbids the cancel stamps on a live
        // order, and these copies are the only record left that it was ever cancelled.
        order.RestoredCancelledAtUtc = order.CancelledAtUtc;
        order.RestoredCancelledByUserId = order.CancelledByUserId;
        order.RestoredCancelReason = order.CancelReason;
        order.RestoredAtUtc = now;
        order.RestoredByUserId = userId;

        order.CancelledAtUtc = null;
        order.CancelledByUserId = null;
        order.CancelReason = null;

        try
        {
            // Saved before the stock work, which saves through the same context: a table race
            // has to surface here, where it can be answered, not inside a stock movement.
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // Almost always ux_open_order_per_table: an order was started on the table between
            // the check above and this save.
            logger.LogWarning(ex, "Restore failed for order {OrderId}", orderId);

            return (OperationResult.Fail(
                "TableTaken", "That table was taken a moment ago. Close or move that order, then restore."),
                PrintResult.Ok());
        }

        try
        {
            // Cancelling put the counter lines' stock back; it goes out again with the order.
            // Never blocks the restore, as stock never blocks a sale — a failure is logged and the
            // line can be put right with a stock adjustment.
            foreach (var line in order.Items.Where(l => !l.IsVoided
                && !l.SendsToKitchen
                && l.LineType != LineType.DealHeader))
            {
                var stock = await deductions.RedeductForRestoreAsync(db, line, userId, ct);

                if (!stock.Succeeded)
                {
                    logger.LogError(
                        "Order {OrderNum}: line {LineNo} restored but stock was not taken out — {Error}",
                        order.OrderNum, line.LineNo, stock.FirstMessage("unknown"));
                }
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Restore failed for order {OrderId} while taking stock out", orderId);

            return (OperationResult.Fail("RestoreFailed", "Couldn't restore that order. Try again."),
                PrintResult.Ok());
        }

        logger.LogInformation(
            "Order {OrderNum} restored by {UserId} (cancelled by {CancelledBy} at {CancelledAt}: {Reason})",
            order.OrderNum, userId, order.RestoredCancelledByUserId, order.RestoredCancelledAtUtc,
            order.RestoredCancelReason);

        var kitchenSawIt = order.Status == OrderStatus.InProgress
            && order.Items.Any(l => l.KotPrintedAtUtc is not null && !l.IsVoided && l.SendsToKitchen);

        var print = kitchenSawIt && printKitchenTicket
            ? await printing.PrintRestoredAsync(order.Id, ct)
            : PrintResult.Ok();

        return (OperationResult.Success, print);
    }

    /// <summary>
    /// The table and area must still be there and free. Refused rather than moved: where the
    /// order goes instead is the owner's call, and the live board already has the move for it.
    /// </summary>
    private static async Task<OperationResult> CheckPlacementAsync(
        AppDbContext db, CustomerOrder order, CancellationToken ct)
    {
        if (order.AreaId is { } areaId
            && !await db.Set<Area>().AsNoTracking().AnyAsync(a => a.Id == areaId && a.IsActive, ct))
        {
            return OperationResult.Fail("AreaInactive", "That order's area has been hidden. Show it again, then restore.");
        }

        if (order.DiningTableId is not { } tableId) return OperationResult.Success;

        var table = await db.Set<DiningTable>().AsNoTracking()
            .Where(t => t.Id == tableId)
            .Select(t => new { t.IsActive, Label = t.Area.Prefix + t.Name })
            .FirstOrDefaultAsync(ct);

        if (table is null || !table.IsActive)
        {
            return OperationResult.Fail("TableInactive", "That order's table has been hidden. Show it again, then restore.");
        }

        var taken = await db.Set<CustomerOrder>().AsNoTracking()
            .AnyAsync(o => o.DiningTableId == tableId
                && o.Id != order.Id
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled, ct);

        return taken
            ? OperationResult.Fail(
                "TableTaken", $"Table {table.Label} has another open order. Close or move it, then restore.")
            : OperationResult.Success;
    }
}

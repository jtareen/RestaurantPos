using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Printing;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// Takes a waiter's cash for all their unpaid orders at once.
///
/// Every order goes through <see cref="OrderStatusService.MarkPaidAsync"/>, the same path as
/// payment at the till, one at a time and each in its own transaction. Settling is never a second
/// way of marking an order paid: it is the till's payment, repeated, without the receipts.
/// </summary>
public sealed class SettlementAdminService(
    IDbContextFactory<AppDbContext> factory,
    SettlementQueryService query,
    OrderStatusService status,
    IReceiptPrinter printer,
    CurrentUser currentUser,
    ILogger<SettlementAdminService> logger)
{
    /// <param name="expectedOrderIds">The orders the owner saw in the confirmation.</param>
    /// <param name="expectedTotalPaisa">The total the owner saw, and the waiter counted out.</param>
    public async Task<(OperationResult Result, SettlementOutcome? Outcome)> SettleAsync(
        SettlementGroupKey key,
        IReadOnlyCollection<int> expectedOrderIds,
        int expectedTotalPaisa,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        // Payment is the owner's alone; a manager runs the till but does not take money.
        if (userId is null || !isOwner)
        {
            return (OperationResult.Fail("Forbidden", "Only the owner can take payment."), null);
        }

        var board = await query.ListAsync(ct);
        var group = board?.Groups.FirstOrDefault(g => g.Key == key);

        if (board is null || group is null || group.UnpaidCount == 0)
        {
            return (OperationResult.Fail("Nothing", "There's nothing left to collect here."), null);
        }

        var settleable = group.Settleable;

        // Checked before anything is paid. A new order, a discount, or a bill paid at the till
        // since the dialog opened would make the cash in hand disagree with what gets marked paid.
        if (!settleable.Select(o => o.Id).ToHashSet().SetEquals(expectedOrderIds)
            || settleable.Sum(o => o.TotalPaisa) != expectedTotalPaisa)
        {
            return (OperationResult.Fail(
                "Changed", "These orders changed since you opened this. Check the new total."), null);
        }

        var settled = new List<SettlementOrderRow>();
        var failed = new List<SettlementFailure>();

        foreach (var order in settleable)
        {
            // Payment is idempotent, so an order paid at the till a moment ago would come back as
            // a success. Looked at first so it is not counted as cash this waiter handed over.
            if (!await StillOpenAsync(order.Id, ct))
            {
                failed.Add(new SettlementFailure(order, "Already paid or closed elsewhere."));
                continue;
            }

            OperationResult result;

            // Caught per order: the ones before it are already paid, and the owner has to be told
            // exactly which, not handed a single error for the lot.
            try
            {
                result = await status.MarkPaidAsync(order.Id, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Settlement failed to mark order {OrderId} paid", order.Id);
                result = OperationResult.Fail("Error", "Something went wrong.");
            }

            if (result.Succeeded)
            {
                settled.Add(order);
            }
            else
            {
                failed.Add(new SettlementFailure(order, result.FirstMessage("Couldn't take payment.")));
            }
        }

        logger.LogInformation(
            "Settled {Settled} of {Total} orders for {Group} ({Amount} paisa) by {UserId}",
            settled.Count, settleable.Count, group.Name, settled.Sum(o => o.TotalPaisa), userId);

        var outcome = new SettlementOutcome(
            key,
            group.Name,
            board.BusinessDate,
            DateTime.Now,
            await DisplayNameAsync(userId, ct),
            settled,
            failed,
            PrintResult.Ok());

        if (settled.Count > 0)
        {
            outcome = outcome with { Print = await PrintSlipAsync(outcome, ct) };
        }

        return (OperationResult.Success, outcome);
    }

    /// <summary>
    /// The slip on the bill printer. Never throws: the orders are already paid, and a dead printer
    /// must only ever cost a reprint.
    /// </summary>
    public async Task<PrintResult> PrintSlipAsync(SettlementOutcome outcome, CancellationToken ct = default)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);

            var settings = await db.Set<RestaurantSettings>().AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == 1, ct);

            var slip = new SettlementSlip(settings?.RestaurantName ?? "", settings?.Address, outcome);

            var result = await printer.PrintAsync(SettlementSlipDocument.Build(slip), ct);

            if (!result.Succeeded)
            {
                logger.LogWarning(
                    "The settlement slip for {Group} did not print: {Error}", outcome.Name, result.Error);
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to print the settlement slip for {Group}", outcome.Name);
            return PrintResult.Fail("Couldn't reach the printer.");
        }
    }

    private async Task<bool> StillOpenAsync(int orderId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<CustomerOrder>().AsNoTracking()
            .AnyAsync(o => o.Id == orderId && o.Status == OrderStatus.InProgress, ct);
    }

    private async Task<string> DisplayNameAsync(string userId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.DisplayName)
            .FirstOrDefaultAsync(ct) ?? "";
    }
}

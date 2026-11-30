using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Licensing;

namespace RestaurantPos.Web.Services.BusinessDays;

/// <summary>What the app bar button shows without opening anything.</summary>
public sealed record BusinessDaySummary(
    int Id, DateOnly BusinessDate, DateTime OpenedAtUtc, int LiveOrderCount, int CompletedCount, int NetSalesPaisa);

/// <summary>An order standing in the way of a rollover.</summary>
public sealed record BlockingOrder(int Id, int OrderNum, OrderStatus Status, string PlacementLabel);

public sealed class BusinessDayService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    LicenseService license,
    ILogger<BusinessDayService> logger)
{
    /// <summary>
    /// The currently open day. There is always exactly one — day 1 is seeded at installation and
    /// the rollover closes and opens inside a single transaction, so no code path has to handle
    /// its absence. Null here means something is genuinely broken, and order creation refuses.
    /// </summary>
    public async Task<BusinessDay?> GetOpenDayAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<BusinessDay>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Status == BusinessDayStatus.Open, ct);
    }

    public async Task<BusinessDaySummary?> GetSummaryAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var day = await db.Set<BusinessDay>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Status == BusinessDayStatus.Open, ct);

        if (day is null) return null;

        var orders = db.Set<CustomerOrder>().AsNoTracking().Where(o => o.BusinessDayId == day.Id);

        var live = await orders.CountAsync(
            o => o.Status != OrderStatus.Completed && o.Status != OrderStatus.Cancelled, ct);

        var completed = await orders.CountAsync(
            o => o.Status == OrderStatus.Completed && !o.IsVoided, ct);

        // Net sales: completed and not voided. A voided sale drops out of its own day whenever
        // the void happened, which is safe because this is a live query, not a stored figure.
        var net = await orders
            .Where(o => o.Status == OrderStatus.Completed && !o.IsVoided)
            .SumAsync(o => (int?)o.TotalPaisa, ct) ?? 0;

        return new BusinessDaySummary(day.Id, day.BusinessDate, day.OpenedAtUtc, live, completed, net);
    }

    /// <summary>
    /// Orders that would be lost by rolling over. Listed rather than counted, because
    /// "4 orders still open - Tables 3, 7, 12 and Garden" is what lets the owner go and deal
    /// with them; a bare number just prompts an override.
    /// </summary>
    public async Task<IReadOnlyList<BlockingOrder>> ListBlockingOrdersAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var day = await db.Set<BusinessDay>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Status == BusinessDayStatus.Open, ct);

        if (day is null) return [];

        return await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.BusinessDayId == day.Id
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled)
            .OrderBy(o => o.OrderNum)
            .Select(o => new BlockingOrder(
                o.Id,
                o.OrderNum,
                o.Status,
                o.OrderType == OrderType.TakeAway
                    ? "Take-away"
                    : o.DiningTable != null
                        ? o.DiningTable.Area.Prefix + o.DiningTable.Name
                        : o.Area != null ? o.Area.Name : "Dine-in"))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Closes the current day and opens the next, in one transaction.
    ///
    /// The partial unique index on <c>status = 'open'</c> is what guarantees the invariant: if
    /// the close fails, the open cannot proceed, and there is never a moment with two open days
    /// or none.
    /// </summary>
    /// <param name="cancelLiveOrders">
    /// The deliberate override. Without an escape hatch, one forgotten order at 2am means the
    /// restaurant cannot open tomorrow; with a silent auto-cancel, real sales vanish unnoticed.
    /// A confirmed override is the middle path, so this must come from a second confirmation.
    /// </param>
    public async Task<OperationResult> RollOverAsync(
        bool cancelLiveOrders = false, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can close the day.");
        }

        // Licensing: a lapsed license can't open a new day. Refused before the transaction, so
        // the current day simply stays open: its live orders can still be paid, and its reports
        // still read. Closing without opening would break the one-open-day invariant that every
        // other code path relies on. After renewal, the rollover works normally.
        if (license.BlockReason() is { } blocked)
        {
            return OperationResult.Fail("Unlicensed", blocked);
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var day = await db.Set<BusinessDay>()
            .FirstOrDefaultAsync(d => d.Status == BusinessDayStatus.Open, ct);

        if (day is null)
        {
            return OperationResult.Fail("NoOpenDay", "There is no open day to close.");
        }

        var live = await db.Set<CustomerOrder>()
            .Where(o => o.BusinessDayId == day.Id
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled)
            .ToListAsync(ct);

        if (live.Count > 0 && !cancelLiveOrders)
        {
            return OperationResult.Fail(
                "LiveOrders",
                $"{live.Count} {(live.Count == 1 ? "order is" : "orders are")} still open. " +
                "Complete or cancel them before starting a new day.");
        }

        var now = DateTime.UtcNow;

        foreach (var order in live)
        {
            order.Status = OrderStatus.Cancelled;
            order.CancelledAtUtc = now;
            order.CancelledByUserId = userId;
            order.CancelReason = "Auto-cancelled at day close";
        }

        day.Status = BusinessDayStatus.Closed;
        day.ClosedAtUtc = now;
        day.ClosedByUserId = userId;

        db.Set<BusinessDay>().Add(new BusinessDay
        {
            // Local date, because a session opened at 2pm and closed at 3am belongs to the day
            // it opened on as far as anyone reading a report is concerned.
            BusinessDate = DateOnly.FromDateTime(DateTime.Now),
            OpenedAtUtc = now,
            Status = BusinessDayStatus.Open,
            OpenedByUserId = userId,
            NextOrderNum = 1
        });

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            logger.LogInformation(
                "Business day {DayId} closed, {Cancelled} orders auto-cancelled", day.Id, live.Count);

            return OperationResult.Success;
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Day rollover failed");

            // Almost always ux_one_open_day: someone else pressed the button at the same moment.
            return OperationResult.Fail(
                "RolloverFailed", "Couldn't close the day. Refresh and check whether it already closed.");
        }
    }
}
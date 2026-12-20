using Microsoft.EntityFrameworkCore;
using MudBlazor;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Components.Common;
using RestaurantPos.Web.Services.Backup;
using RestaurantPos.Web.Services.Inventory;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Dashboard;

/// <summary>
/// Everything the dashboard shows that no existing service already answers.
///
/// Deliberately thin. Sales figures come from <c>OrderHistoryService</c> and stock figures from
/// <c>InventoryQueryService</c>, because a dashboard that computes its own version of "net sales"
/// or "needs buying" is a dashboard that will one day disagree with the page it links to — and
/// the owner will believe whichever one is worse.
///
/// Methods taking a <see cref="DatePeriod"/> describe a flow and follow the page's range.
/// Methods without one describe a position and never do.
/// </summary>
public sealed class DashboardService(
    IDbContextFactory<AppDbContext> factory,
    InventoryQueryService inventory,
    BackupService backups,
    BackupSettingsStore backupSettings)
{
    // ---- live service (never filtered) ----

    /// <summary>
    /// Where live orders are sitting, and whether anything has been sitting too long.
    ///
    /// Grouped in memory on purpose: live orders number in the tens at the very worst, and the
    /// stage buckets have to include stages holding nothing — a column that vanishes when it
    /// empties is a column the owner stops trusting.
    /// </summary>
    public async Task<LiveService> LiveAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var stages = await db.Set<OrderStage>().AsNoTracking()
            .Where(s => s.IsActive)
            .OrderBy(s => s.SortOrder)
            .Select(s => new { s.Id, s.Name })
            .ToListAsync(ct);

        var live = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Status != OrderStatus.Completed && o.Status != OrderStatus.Cancelled)
            .Select(o => new
            {
                o.OrderNum,
                o.Status,
                o.OrderStageId,
                o.DiningTableId,
                o.OrderType,
                o.CreatedAtUtc,
                o.ConfirmedAtUtc,
                o.StageEnteredAtUtc,
                TableCode = o.DiningTable != null
                    ? o.DiningTable.Area.Prefix + o.DiningTable.Name
                    : null,
                AreaName = o.Area != null ? o.Area.Name : null
            })
            .ToListAsync(ct);

        var activeTables = await db.Set<DiningTable>().AsNoTracking()
            .CountAsync(t => t.IsActive && t.Area.IsActive, ct);

        var buckets = stages
            .Select(s => new StageCount(s.Id, s.Name, live.Count(o => o.OrderStageId == s.Id)))
            .ToList();

        // Age is measured from the stage it is in now, not from when the order was taken. An
        // order that has been open ninety minutes because the table is still eating is fine; one
        // that has sat in "Ready" for twenty is not.
        var oldest = live
            .Where(o => o.Status != OrderStatus.Pending)
            .Select(o => new
            {
                Since = o.StageEnteredAtUtc ?? o.ConfirmedAtUtc ?? o.CreatedAtUtc,
                Label = o.OrderType == OrderType.TakeAway
                    ? $"#{o.OrderNum} take-away"
                    : $"#{o.OrderNum} {o.TableCode ?? o.AreaName ?? "dine-in"}"
            })
            .OrderBy(o => o.Since)
            .FirstOrDefault();

        return new LiveService(
            live.Count(o => o.Status == OrderStatus.Pending),
            live.Count(o => o.Status == OrderStatus.InProgress),
            buckets,
            oldest is null ? null : (int)Math.Max((DateTime.UtcNow - oldest.Since).TotalMinutes, 0),
            oldest?.Label,
            live.Select(o => o.DiningTableId).Where(id => id != null).Distinct().Count(),
            activeTables);
    }

    // ---- the trend ----

    /// <summary>
    /// Net takings across the selected range, oldest first.
    ///
    /// Two rules shape this. Points are trading sessions, not calendar days — a restaurant that
    /// shuts on Mondays should see trading days rather than zero bars that mean nothing went
    /// wrong. And a range too short to draw is extended backwards to
    /// <paramref name="minPoints"/>: one bar for "today" says nothing at all, so the chart keeps
    /// showing the run-up whatever range is picked.
    /// </summary>
    public async Task<IReadOnlyList<SalesBar>> TrendAsync(
        DatePeriod range, int minPoints = 14, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var to = range.To ?? DateOnly.FromDateTime(DateTime.Now);

        var days = await db.Set<BusinessDay>().AsNoTracking()
            .Where(d => d.BusinessDate <= to
                        && (range.From == null || d.BusinessDate >= range.From))
            .OrderByDescending(d => d.Id)
            .Select(d => new { d.Id, d.BusinessDate })
            .ToListAsync(ct);

        if (days.Count < minPoints)
        {
            // Not enough inside the range to draw. Reach further back rather than render three
            // lonely bars — the shape of the run-up is the point of the chart.
            days = await db.Set<BusinessDay>().AsNoTracking()
                .Where(d => d.BusinessDate <= to)
                .OrderByDescending(d => d.Id)
                .Take(minPoints)
                .Select(d => new { d.Id, d.BusinessDate })
                .ToListAsync(ct);
        }

        if (days.Count == 0) return [];

        var ids = days.Select(d => d.Id).ToList();

        var totals = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => ids.Contains(o.BusinessDayId)
                        && o.Status == OrderStatus.Completed
                        && !o.IsVoided)
            .GroupBy(o => o.BusinessDayId)
            .Select(g => new
            {
                BusinessDayId = g.Key,
                Net = g.Sum(o => o.TotalPaisa),
                Count = g.Count()
            })
            .ToDictionaryAsync(x => x.BusinessDayId, ct);

        // What the food on those bills actually cost. Dated through the order rather than the
        // movement's own timestamp, so a deduction that ran just after midnight still belongs to
        // the session that sold it.
        var costs = await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.MovementType == MovementType.Sale
                        && m.TotalCostPaisa != null
                        && m.OrderItem != null
                        && ids.Contains(m.OrderItem.Order.BusinessDayId))
            .GroupBy(m => m.OrderItem!.Order.BusinessDayId)
            .Select(g => new
            {
                BusinessDayId = g.Key,

                // Signed by the quantity, not by the cost. ck_movement_cost_non_negative forces
                // cost to be stored positive, so a reversal — stock going back with a positive
                // quantity — would otherwise add to the cost of sales instead of cancelling it.
                Cost = g.Sum(m => m.QuantityBase < 0
                    ? m.TotalCostPaisa!.Value
                    : -m.TotalCostPaisa!.Value)
            })
            .ToDictionaryAsync(x => x.BusinessDayId, x => x.Cost, ct);

        var points = days
            .OrderBy(d => d.Id)
            .Select(d => (
                d.BusinessDate,
                Net: totals.TryGetValue(d.Id, out var t) ? t.Net : 0,
                Count: totals.TryGetValue(d.Id, out var c) ? c.Count : 0,
                Cost: costs.TryGetValue(d.Id, out var k) ? k : 0))
            .ToList();

        return Bucket(points, Ranges.BucketFor(points.Select(p => p.BusinessDate)));
    }

    /// <summary>
    /// Folds trading days into whatever a single point should cover. Sessions sharing a date —
    /// two rollovers in one evening — collapse into one point here, which is why the chart never
    /// shows two bars wearing the same label.
    /// </summary>
    private static List<SalesBar> Bucket(
        List<(DateOnly BusinessDate, int Net, int Count, int Cost)> points, TrendBucket bucket) =>
        points
            .GroupBy(p => bucket switch
            {
                TrendBucket.Week => p.BusinessDate.AddDays(-(((int)p.BusinessDate.DayOfWeek + 6) % 7)),
                TrendBucket.Month => new DateOnly(p.BusinessDate.Year, p.BusinessDate.Month, 1),
                _ => p.BusinessDate
            })
            .OrderBy(g => g.Key)
            .Select(g => new SalesBar(
                g.Key,
                bucket switch
                {
                    TrendBucket.Week => $"w/c {g.Key:d MMM}",
                    TrendBucket.Month => g.Key.ToString("MMMM yyyy"),
                    _ => g.Key.ToString("d MMM")
                },
                bucket switch
                {
                    TrendBucket.Week => g.Key.ToString("dd"),
                    TrendBucket.Month => g.Key.ToString("MMM"),
                    _ => g.Key.ToString("dd")
                },
                g.Sum(p => p.Net),
                g.Sum(p => p.Count),
                g.Sum(p => p.Cost)))
            .ToList();

    // ---- top sellers ----

    /// <summary>
    /// What earned most over the range.
    ///
    /// Deal components are excluded and deal headers counted instead: a Family Deal is one sale
    /// at one price, and counting both the bundle and the four dishes inside it would have the
    /// list adding up to more than the period took.
    /// </summary>
    public async Task<IReadOnlyList<TopSeller>> TopSellersAsync(
        DatePeriod range, int take = 6, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var rows = await SoldLines(db, range)
            .GroupBy(l => l.LineType == LineType.DealHeader
                ? l.DealNameSnapshot
                : l.ItemNameSnapshot)
            .Select(g => new
            {
                Name = g.Key,
                Quantity = g.Sum(l => l.Quantity - l.VoidedQuantity),
                Revenue = g.Sum(l => l.UnitPricePaisa * (l.Quantity - l.VoidedQuantity))
            })
            .OrderByDescending(g => g.Revenue)
            .Take(take)
            .ToListAsync(ct);

        return rows
            .Select(r => new TopSeller(r.Name ?? "Unnamed", r.Quantity, r.Revenue))
            .ToList();
    }

    // ---- shares ----

    /// <summary>
    /// Orders per waiter over the range, top few plus everyone else.
    ///
    /// Grouped and named by the same rule as the settlement page and the day report, so all three
    /// credit an order to the same waiter or counter.
    ///
    /// Counted on orders rather than takings on purpose. Takings reward whoever happened to serve
    /// the big tables, and a waiter cannot choose their section — orders taken is the part of the
    /// job they actually control.
    /// </summary>
    public async Task<IReadOnlyList<Slice>> WaiterSharesAsync(
        DatePeriod range, int top = 4, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Counted in the database first: the range can be the restaurant's whole history, and the
        // rule only needs each creator and waiter pair once.
        var counts = await SoldOrders(db, range)
            .GroupBy(o => new { o.TakenByUserId, o.AssignedWaiterUserId })
            .Select(g => new { g.Key.TakenByUserId, g.Key.AssignedWaiterUserId, Orders = g.Count() })
            .ToListAsync(ct);

        if (counts.Count == 0) return [];

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        var waiterIds = await OrderWaiterName.WaiterIdsAsync(db, counts.Select(c => c.TakenByUserId), ct);

        var groups = counts
            .GroupBy(c => OrderWaiterName.GroupKeyFor(
                c.AssignedWaiterUserId, c.TakenByUserId, waiterIds.Contains(c.TakenByUserId), assignOn))
            .Select(g => new { g.Key, Orders = g.Sum(c => c.Orders) })
            .ToList();

        var ids = groups.Select(g => g.Key.UserId).Distinct().ToList();

        // Display names, not usernames. An owner reads a rota, not an email address.
        var names = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName })
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);

        return Shares.TopWithOther(
            groups.Select(g => (
                Label: g.Key.DisplayName(names.GetValueOrDefault(g.Key.UserId, "—")),
                Value: g.Orders)),
            top,
            value => $"{value} order{(value == 1 ? "" : "s")}");
    }

    /// <summary>
    /// What sold most by plate count over the range, top few plus everything else.
    ///
    /// By quantity rather than takings, unlike the top-earners table beside it. The two answer
    /// different questions — what the kitchen is cooking most, against what is earning most — and
    /// a restaurant where those disagree has found something worth knowing.
    /// </summary>
    public async Task<IReadOnlyList<Slice>> ItemSharesAsync(
        DatePeriod range, int top = 4, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var rows = await SoldLines(db, range)
            .GroupBy(l => l.LineType == LineType.DealHeader
                ? l.DealNameSnapshot
                : l.ItemNameSnapshot)
            .Select(g => new
            {
                Name = g.Key,
                Quantity = g.Sum(l => l.Quantity - l.VoidedQuantity)
            })
            .ToListAsync(ct);

        return Shares.TopWithOther(
            rows.Select(r => (Label: r.Name ?? "Unnamed", Value: r.Quantity)),
            top,
            value => $"{value} sold",
            "Everything else");
    }

    /// <summary>
    /// Paid, unvoided orders inside the range. One definition, shared — the pies and the
    /// top-earners table disagreeing about what counts as a sale would be worse than either
    /// being wrong on its own.
    /// </summary>
    private static IQueryable<CustomerOrder> SoldOrders(AppDbContext db, DatePeriod range) =>
        db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Completed
                        && !o.IsVoided
                        && (range.From == null || o.BusinessDay.BusinessDate >= range.From)
                        && (range.To == null || o.BusinessDay.BusinessDate <= range.To));

    private static IQueryable<OrderItem> SoldLines(AppDbContext db, DatePeriod range) =>
        db.Set<OrderItem>().AsNoTracking()
            .Where(l => l.LineType != LineType.DealComponent
                        && !l.IsVoided
                        && l.Order.Status == OrderStatus.Completed
                        && !l.Order.IsVoided
                        && (range.From == null || l.Order.BusinessDay.BusinessDate >= range.From)
                        && (range.To == null || l.Order.BusinessDay.BusinessDate <= range.To));

    // ---- money out ----

    /// <summary>
    /// Spend follows the range; what is owed does not. See <see cref="MoneyOut"/> for why.
    /// </summary>
    public async Task<MoneyOut> MoneyAsync(DatePeriod range, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var today = DateOnly.FromDateTime(DateTime.Now);

        // A supplier's balance is the sum of their ledger, never a stored column. Only positive
        // balances are payable — a negative one means the restaurant is in advance, and folding
        // that into the total would quietly understate what is owed elsewhere.
        var balances = await db.Set<SupplierLedgerEntry>().AsNoTracking()
            .GroupBy(e => e.SupplierId)
            .Select(g => g.Sum(e => e.AmountPaisa))
            .ToListAsync(ct);

        var owed = balances.Where(b => b > 0).ToList();

        var overdue = await OverduePurchasesAsync(db, today, ct);

        var unpaid = await db.Set<Expense>().AsNoTracking()
            .Where(e => e.PaymentStatus == ExpensePaymentStatus.Unpaid)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Total = g.Sum(e => e.AmountPaisa) })
            .FirstOrDefaultAsync(ct);

        var purchases = await db.Set<Purchase>().AsNoTracking()
            .Where(p => !p.IsVoided
                        && (range.From == null || p.PurchaseDate >= range.From)
                        && (range.To == null || p.PurchaseDate <= range.To))
            .SumAsync(p => (int?)p.TotalPaisa, ct) ?? 0;

        var expenses = await db.Set<Expense>().AsNoTracking()
            .Where(e => (range.From == null || e.ExpenseDate >= range.From)
                        && (range.To == null || e.ExpenseDate <= range.To))
            .SumAsync(e => (int?)e.AmountPaisa, ct) ?? 0;

        var expensesPaid = await db.Set<Expense>().AsNoTracking()
            .Where(e => e.PaymentStatus == ExpensePaymentStatus.Paid
                        && (range.From == null || e.ExpenseDate >= range.From)
                        && (range.To == null || e.ExpenseDate <= range.To))
            .SumAsync(e => (int?)e.AmountPaisa, ct) ?? 0;

        // Money that actually left, net of refunds. A payment is positive out, a refund received
        // is money back — netting them here is what makes this comparable to the till.
        var supplierCash = await db.Set<SupplierPayment>().AsNoTracking()
            .Where(p => !p.IsVoided
                        && (range.From == null || p.PaymentDate >= range.From)
                        && (range.To == null || p.PaymentDate <= range.To))
            .SumAsync(p => (int?)(p.Direction == PaymentDirection.Paid
                ? p.AmountPaisa
                : -p.AmountPaisa), ct) ?? 0;

        var (foodCost, trackedFrom) = await FoodCostAsync(db, range, ct);

        return new MoneyOut(
            owed.Sum(),
            owed.Count,
            overdue.Count,
            overdue.Sum(o => o.OutstandingPaisa),
            unpaid?.Count ?? 0,
            unpaid?.Total ?? 0,
            purchases,
            expenses,
            supplierCash,
            expensesPaid,
            foodCost,
            trackedFrom);
    }

    /// <summary>
    /// What the food sold in this range cost, and the first date any cost was recorded.
    ///
    /// Only sale movements carrying a cost count. Sales taken before cost stamping was switched
    /// on have none, and counting them as zero would report a margin of 100% on a night that
    /// really made forty. The second value is what lets the page say so rather than mislead.
    /// </summary>
    private static async Task<(int Cost, DateOnly? TrackedFrom)> FoodCostAsync(
        AppDbContext db, DatePeriod range, CancellationToken ct)
    {
        var sales = db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.MovementType == MovementType.Sale
                        && m.TotalCostPaisa != null
                        && m.OrderItem != null);

        var trackedFrom = await sales
            .MinAsync(m => (DateOnly?)m.OrderItem!.Order.BusinessDay.BusinessDate, ct);

        var cost = await sales
            .Where(m => (range.From == null || m.OrderItem!.Order.BusinessDay.BusinessDate >= range.From)
                        && (range.To == null || m.OrderItem!.Order.BusinessDay.BusinessDate <= range.To))
            .SumAsync(m => (int?)(m.QuantityBase < 0
                ? m.TotalCostPaisa!.Value
                : -m.TotalCostPaisa!.Value), ct) ?? 0;

        return (cost, trackedFrom);
    }

    private sealed record OverduePurchase(
        int Id, string PurchaseNo, string SupplierName, DateOnly DueDate, int OutstandingPaisa);

    /// <summary>
    /// Bills past their due date with money still on them.
    ///
    /// Outstanding is the bill less what has been allocated against it less what went back.
    /// Allocations belonging to a voided payment are excluded — voiding a payment does not
    /// unwrite its allocation rows, so counting them would show a settled bill against a
    /// supplier who never actually got paid.
    /// </summary>
    private static async Task<List<OverduePurchase>> OverduePurchasesAsync(
        AppDbContext db, DateOnly today, CancellationToken ct)
    {
        var candidates = await db.Set<Purchase>().AsNoTracking()
            .Where(p => !p.IsVoided && p.DueDate != null && p.DueDate < today)
            .Select(p => new
            {
                p.Id,
                p.PurchaseNo,
                SupplierName = p.Supplier.Name,
                DueDate = p.DueDate!.Value,
                Outstanding = p.TotalPaisa
                    - p.Allocations
                        .Where(a => !a.SupplierPayment.IsVoided)
                        .Sum(a => (int?)a.AmountPaisa) ?? 0
            })
            .ToListAsync(ct);

        if (candidates.Count == 0) return [];

        var ids = candidates.Select(c => c.Id).ToList();

        var returned = await db.Set<PurchaseReturn>().AsNoTracking()
            .Where(r => ids.Contains(r.PurchaseId) && !r.IsVoided)
            .GroupBy(r => r.PurchaseId)
            .Select(g => new { PurchaseId = g.Key, Total = g.Sum(r => r.TotalPaisa) })
            .ToDictionaryAsync(x => x.PurchaseId, x => x.Total, ct);

        return candidates
            .Select(c => new OverduePurchase(
                c.Id,
                c.PurchaseNo,
                c.SupplierName,
                c.DueDate,
                c.Outstanding - (returned.TryGetValue(c.Id, out var back) ? back : 0)))
            .Where(c => c.OutstandingPaisa > 0)
            .OrderBy(c => c.DueDate)
            .ToList();
    }

    // ---- the attention list (never filtered) ----

    /// <summary>
    /// One list, worst first. Everything here is something the owner can act on today, and each
    /// row links to the page where acting on it happens — a dashboard that only reports is a
    /// dashboard nobody opens twice.
    ///
    /// Never filtered by the range. Every item is a live problem; a list of things that were
    /// wrong last March would be a report, not a to-do list.
    /// </summary>
    public async Task<IReadOnlyList<AttentionItem>> AttentionAsync(CancellationToken ct = default)
    {
        var items = new List<AttentionItem>();

        var stock = await inventory.SummaryAsync(ct);

        if (stock.OutOfStockCount > 0)
        {
            items.Add(new AttentionItem(
                AttentionLevel.Critical,
                Icons.Material.Outlined.RemoveShoppingCart,
                $"{stock.OutOfStockCount} ingredient{(stock.OutOfStockCount == 1 ? "" : "s")} at zero",
                "Nothing left in any room.",
                "/inventory/stock"));
        }

        if (stock.ExpiredCount > 0)
        {
            items.Add(new AttentionItem(
                AttentionLevel.Critical,
                Icons.Material.Outlined.DeleteSweep,
                $"{stock.ExpiredCount} batch{(stock.ExpiredCount == 1 ? "" : "es")} expired",
                "Past their date and still counted as stock.",
                "/inventory/stock"));
        }

        var lowOnly = stock.NeedsBuyingCount - stock.OutOfStockCount;

        if (lowOnly > 0)
        {
            items.Add(new AttentionItem(
                AttentionLevel.Warning,
                Icons.Material.Outlined.Inventory2,
                $"{lowOnly} ingredient{(lowOnly == 1 ? "" : "s")} running low",
                "At or below the reorder level.",
                "/inventory"));
        }

        if (stock.ExpiringCount > 0)
        {
            items.Add(new AttentionItem(
                AttentionLevel.Warning,
                Icons.Material.Outlined.Schedule,
                $"{stock.ExpiringCount} batch{(stock.ExpiringCount == 1 ? "" : "es")} expiring soon",
                "Use them before they have to be thrown.",
                "/inventory/stock"));
        }

        // Positions only, so the range is irrelevant here — DatePeriod.None keeps the spend
        // figures out of it entirely.
        var money = await MoneyAsync(DatePeriod.None, ct);

        if (money.OverdueCount > 0)
        {
            items.Add(new AttentionItem(
                AttentionLevel.Critical,
                Icons.Material.Outlined.EventBusy,
                $"{money.OverdueCount} supplier bill{(money.OverdueCount == 1 ? "" : "s")} overdue",
                $"{money.OverdueText} past its due date.",
                "/inventory/purchases"));
        }

        if (money.UnpaidExpenseCount > 0)
        {
            items.Add(new AttentionItem(
                AttentionLevel.Info,
                Icons.Material.Outlined.ReceiptLong,
                $"{money.UnpaidExpenseCount} expense{(money.UnpaidExpenseCount == 1 ? "" : "s")} unpaid",
                $"{Money.Format(money.UnpaidExpensePaisa)} entered but not paid out.",
                "/expenses"));
        }

        if (stock.PendingDeductionCount > 0)
        {
            items.Add(new AttentionItem(
                AttentionLevel.Warning,
                Icons.Material.Outlined.SyncProblem,
                $"{stock.PendingDeductionCount} line{(stock.PendingDeductionCount == 1 ? "" : "s")} not deducted",
                "Printed for the kitchen but stock never came off.",
                "/inventory/stock"));
        }

        items.AddRange(await BackupAttentionAsync(ct));

        return items
            .OrderByDescending(i => i.Level)
            .ToList();
    }

    /// <summary>
    /// On the dashboard rather than only on the settings page, because the one thing an owner
    /// never goes looking for is the backup that has been failing quietly since March.
    /// </summary>
    private async Task<IEnumerable<AttentionItem>> BackupAttentionAsync(CancellationToken ct)
    {
        var last = await backups.LastSuccessfulAsync(ct);

        if (last is null)
        {
            return
            [
                new AttentionItem(
                    AttentionLevel.Critical,
                    Icons.Material.Outlined.CloudOff,
                    "Nothing has ever been backed up",
                    "One disk failure would take everything.",
                    "/settings/backup")
            ];
        }

        var age = DateTime.UtcNow - last.CreatedAtUtc;
        var stale = TimeSpan.FromHours(backupSettings.Current.StaleAfterHours);

        if (age <= stale) return [];

        var days = (int)age.TotalDays;

        return
        [
            new AttentionItem(
                AttentionLevel.Warning,
                Icons.Material.Outlined.CloudOff,
                "Backup is out of date",
                days >= 1
                    ? $"Last one was {days} day{(days == 1 ? "" : "s")} ago."
                    : $"Last one was {(int)age.TotalHours} hours ago.",
                "/settings/backup")
        ];
    }
}
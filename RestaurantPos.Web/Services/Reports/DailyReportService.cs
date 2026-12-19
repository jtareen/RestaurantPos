using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Reports;

/// <summary>
/// Closes off one business day: what sold, who sold it, what it cost, and what went out.
///
/// Everything on the report belongs to the same session. Orders join on
/// <c>business_day_id</c>; expenses, payments and purchases have no such column and their own
/// dates are backdatable, so they join on when they were entered — between the day opening and
/// its close, or now while it is still open. Both halves answer to one clock, and a session
/// running past midnight stays whole.
///
/// Its own service rather than a slice of <c>DashboardService</c>, because the two answer
/// different questions and change for different reasons. The dashboard reports a <em>date
/// range</em> and deliberately mixes flow with live position — "what do I owe right now" belongs
/// on a dashboard and has no place on a day report, which has to be true of one evening forever
/// after it is printed.
/// </summary>
public sealed class DailyReportService(IDbContextFactory<AppDbContext> factory)
{
    /// <summary>
    /// Days to choose from, newest first. Capped — an owner scrolling a year of days is looking
    /// for a date, and that wants a date picker rather than a longer list.
    /// </summary>
    public async Task<IReadOnlyList<BusinessDayOption>> ListDaysAsync(
        int take = 60, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<BusinessDay>().AsNoTracking()
            .OrderByDescending(d => d.OpenedAtUtc)
            .Take(take)
            .Select(d => new BusinessDayOption(
                d.Id,
                d.BusinessDate,
                d.OpenedAtUtc,
                d.Status == BusinessDayStatus.Open,
                d.Orders
                    .Where(o => o.Status == OrderStatus.Completed && !o.IsVoided)
                    .Sum(o => (int?)o.TotalPaisa) ?? 0))
            .ToListAsync(ct);
    }

    public async Task<int?> OpenDayIdAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<BusinessDay>().AsNoTracking()
            .Where(d => d.Status == BusinessDayStatus.Open)
            .Select(d => (int?)d.Id)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<DailyReport?> BuildAsync(int businessDayId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var day = await db.Set<BusinessDay>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == businessDayId, ct);

        if (day is null) return null;

        var settings = await db.Set<RestaurantSettings>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == 1, ct);

        var orders = db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.BusinessDayId == businessDayId);

        // Completed and not voided. A void drops the sale out of the day it belonged to, which
        // is safe because this is computed on every read rather than stored at rollover.
        var sold = orders.Where(o => o.Status == OrderStatus.Completed && !o.IsVoided);

        var totals = await sold
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                Subtotal = g.Sum(o => o.SubtotalPaisa),
                Discount = g.Sum(o => o.DiscountPaisa),
                Service = g.Sum(o => o.ServiceChargePaisa),
                Tax = g.Sum(o => o.TaxPaisa),
                Rounding = g.Sum(o => o.RoundingAdjustmentPaisa),
                Net = g.Sum(o => o.TotalPaisa),
                DineInCount = g.Count(o => o.OrderType == OrderType.DineIn),
                DineIn = g.Sum(o => o.OrderType == OrderType.DineIn ? o.TotalPaisa : 0),
                TakeAwayCount = g.Count(o => o.OrderType == OrderType.TakeAway),
                TakeAway = g.Sum(o => o.OrderType == OrderType.TakeAway ? o.TotalPaisa : 0)
            })
            .FirstOrDefaultAsync(ct);

        var cancelled = await orders.CountAsync(o => o.Status == OrderStatus.Cancelled, ct);

        var voided = await orders
            .Where(o => o.IsVoided)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Total = g.Sum(o => o.TotalPaisa) })
            .FirstOrDefaultAsync(ct);

        var waiters = await WaitersAsync(db, businessDayId, ct);
        var items = await ItemsAsync(db, businessDayId, ct);
        var foodCost = await FoodCostAsync(db, businessDayId, ct);

        // No expense, payment or purchase carries a business day, and their own dates are
        // backdatable — so they are matched on when they were *entered*, between this day
        // opening and its close. An open day runs to now.
        var fromUtc = day.OpenedAtUtc;
        var toUtc = day.ClosedAtUtc ?? DateTime.UtcNow;

        var expenses = await ExpensesAsync(db, fromUtc, toUtc, ct);
        var payments = await PaymentsAsync(db, fromUtc, toUtc, ct);
        var purchases = await PurchasesAsync(db, fromUtc, toUtc, ct);

        var names = await ResolveNamesAsync(db, [day.OpenedByUserId, day.ClosedByUserId], ct);

        return new DailyReport
        {
            RestaurantName = settings?.RestaurantName ?? "",
            Address = settings?.Address,
            Phone = settings?.Phone,
            Logo = await ReadLogoAsync(settings?.LogoPath, ct),

            BusinessDayId = day.Id,
            BusinessDate = day.BusinessDate,
            OpenedAtLocal = day.OpenedAtUtc.ToLocalTime(),
            ClosedAtLocal = day.ClosedAtUtc?.ToLocalTime(),
            IsOpen = day.Status == BusinessDayStatus.Open,
            OpenedBy = names.GetValueOrDefault(day.OpenedByUserId),
            ClosedBy = day.ClosedByUserId is null ? null : names.GetValueOrDefault(day.ClosedByUserId),
            PrintedAtLocal = DateTime.Now,

            OrderCount = totals?.Count ?? 0,
            CancelledCount = cancelled,
            VoidedCount = voided?.Count ?? 0,
            VoidedPaisa = voided?.Total ?? 0,

            SubtotalPaisa = totals?.Subtotal ?? 0,
            DiscountPaisa = totals?.Discount ?? 0,
            ServiceChargePaisa = totals?.Service ?? 0,
            TaxPaisa = totals?.Tax ?? 0,
            RoundingPaisa = totals?.Rounding ?? 0,
            NetPaisa = totals?.Net ?? 0,

            DineInCount = totals?.DineInCount ?? 0,
            DineInPaisa = totals?.DineIn ?? 0,
            TakeAwayCount = totals?.TakeAwayCount ?? 0,
            TakeAwayPaisa = totals?.TakeAway ?? 0,

            Waiters = waiters,
            Items = items,
            FoodCostPaisa = foodCost,

            Expenses = expenses,
            SupplierPayments = payments,
            Purchases = purchases
        };
    }

    // ---- sections ----

    /// <summary>
    /// Grouped by who answers for the money, by the same rule as the settlement page, so the day
    /// report and the cash each waiter handed over always show the same figures. With waiter
    /// assignment off that is simply whoever took the order, as it always was.
    /// </summary>
    private static async Task<List<WaiterSales>> WaitersAsync(
        AppDbContext db, int businessDayId, CancellationToken ct)
    {
        var rows = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.BusinessDayId == businessDayId
                        && o.Status == OrderStatus.Completed
                        && !o.IsVoided)
            .Select(o => new { o.TakenByUserId, o.AssignedWaiterUserId, o.TotalPaisa })
            .ToListAsync(ct);

        if (rows.Count == 0) return [];

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        var waiterIds = await OrderWaiterName.WaiterIdsAsync(db, rows.Select(r => r.TakenByUserId), ct);

        var groups = rows
            .GroupBy(r => OrderWaiterName.GroupKeyFor(
                r.AssignedWaiterUserId, r.TakenByUserId, waiterIds.Contains(r.TakenByUserId), assignOn))
            .Select(g => new { g.Key, Orders = g.Count(), Amount = g.Sum(r => r.TotalPaisa) })
            .ToList();

        var ids = groups.Select(g => g.Key.UserId).Distinct().ToList();

        var names = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);

        return groups
            .Select(g => new WaiterSales(
                g.Key.DisplayName(names.GetValueOrDefault(g.Key.UserId, "—")), g.Orders, g.Amount))
            .OrderByDescending(w => w.AmountPaisa)
            .ToList();
    }

    /// <summary>
    /// What was charged for, by name.
    ///
    /// Deal components are skipped: they carry no price, and listing them would make a deal
    /// appear three times on a report that is supposed to add up to the day's takings. The deal
    /// itself appears once, under its own name.
    ///
    /// Quantity is billable quantity — a line with three of five cancelled sold two. Grouped on
    /// the snapshotted name, so a dish renamed next month does not retitle last night's report.
    /// </summary>
    private static async Task<List<ItemSales>> ItemsAsync(
        AppDbContext db, int businessDayId, CancellationToken ct)
    {
        var lines = await db.Set<OrderItem>().AsNoTracking()
            .Where(l => l.Order.BusinessDayId == businessDayId
                        && l.Order.Status == OrderStatus.Completed
                        && !l.Order.IsVoided
                        && !l.IsVoided
                        && l.LineType != LineType.DealComponent)
            .Select(l => new
            {
                l.LineType,
                l.ItemNameSnapshot,
                l.VariantNameSnapshot,
                l.DealNameSnapshot,
                l.Quantity,
                l.VoidedQuantity,
                l.UnitPricePaisa
            })
            .ToListAsync(ct);

        return lines
            .Select(l => new
            {
                Name = l.LineType == LineType.DealHeader
                    ? l.DealNameSnapshot ?? "Deal"
                    : string.IsNullOrWhiteSpace(l.VariantNameSnapshot)
                        ? l.ItemNameSnapshot ?? "Item"
                        : $"{l.ItemNameSnapshot} ({l.VariantNameSnapshot})",
                Quantity = l.Quantity - l.VoidedQuantity,
                Amount = (l.Quantity - l.VoidedQuantity) * l.UnitPricePaisa
            })
            .Where(l => l.Quantity > 0)
            .GroupBy(l => l.Name)
            .Select(g => new ItemSales(g.Key, g.Sum(l => l.Quantity), g.Sum(l => l.Amount)))
            .OrderByDescending(i => i.AmountPaisa)
            .ThenBy(i => i.Name)
            .ToList();
    }

    /// <summary>
    /// What the food sold today cost, from the cost stamped on each sale movement.
    ///
    /// Only movements carrying a cost count. A sale taken before cost stamping was switched on
    /// has none, and treating that as zero would report a margin the night did not make.
    /// </summary>
    private static async Task<int> FoodCostAsync(
        AppDbContext db, int businessDayId, CancellationToken ct) =>
        await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.MovementType == MovementType.Sale
                        && m.TotalCostPaisa != null
                        && m.OrderItem != null
                        && m.OrderItem!.Order.BusinessDayId == businessDayId)
            // A sale is a negative movement; its reversal is positive and nets itself out.
            .SumAsync(m => (int?)(m.QuantityBase < 0
                ? m.TotalCostPaisa!.Value
                : -m.TotalCostPaisa!.Value), ct) ?? 0;

    private static async Task<List<ExpenseLine>> ExpensesAsync(
        AppDbContext db, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var rows = await db.Set<Expense>().AsNoTracking()
            .Where(e => e.CreatedAtUtc >= fromUtc && e.CreatedAtUtc <= toUtc)
            .GroupBy(e => e.ExpenseCategory.Name)
            .Select(g => new ExpenseLine(
                g.Key,
                g.Sum(e => e.PaymentStatus == ExpensePaymentStatus.Paid ? e.AmountPaisa : 0),
                g.Sum(e => e.PaymentStatus == ExpensePaymentStatus.Unpaid ? e.AmountPaisa : 0)))
            .ToListAsync(ct);

        return rows.OrderByDescending(e => e.TotalPaisa).ToList();
    }

    /// <summary>
    /// Cash handed to suppliers, net of refunds received back on the same day. Netting is what
    /// makes the figure comparable to the drawer.
    /// </summary>
    private static async Task<List<SupplierPaymentLine>> PaymentsAsync(
        AppDbContext db, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var rows = await db.Set<SupplierPayment>().AsNoTracking()
            .Where(p => !p.IsVoided && p.CreatedAtUtc >= fromUtc && p.CreatedAtUtc <= toUtc)
            .GroupBy(p => p.Supplier.Name)
            .Select(g => new SupplierPaymentLine(
                g.Key,
                g.Sum(p => p.Direction == PaymentDirection.Paid ? p.AmountPaisa : -p.AmountPaisa)))
            .ToListAsync(ct);

        return rows
            .Where(p => p.AmountPaisa != 0)
            .OrderByDescending(p => p.AmountPaisa)
            .ToList();
    }

    private static async Task<List<PurchaseLineSummary>> PurchasesAsync(
        AppDbContext db, DateTime fromUtc, DateTime toUtc, CancellationToken ct) =>
        await db.Set<Purchase>().AsNoTracking()
            .Where(p => !p.IsVoided && p.CreatedAtUtc >= fromUtc && p.CreatedAtUtc <= toUtc)
            .OrderBy(p => p.PurchaseNo)
            .Select(p => new PurchaseLineSummary(p.Supplier.Name, p.PurchaseNo, p.TotalPaisa))
            .ToListAsync(ct);

    // ---- helpers ----

    private static async Task<Dictionary<string, string>> ResolveNamesAsync(
        AppDbContext db, IEnumerable<string?> userIds, CancellationToken ct)
    {
        var ids = userIds.Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();

        if (ids.Count == 0) return [];

        return await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
    }

    /// <summary>A missing logo is not a reason to fail a report.</summary>
    private static async Task<byte[]?> ReadLogoAsync(string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        try
        {
            return File.Exists(path) ? await File.ReadAllBytesAsync(path, ct) : null;
        }
        catch
        {
            return null;
        }
    }
}
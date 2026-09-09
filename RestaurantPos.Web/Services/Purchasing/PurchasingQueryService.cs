using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>
/// Every read the purchasing screens make. No writes, ever.
///
/// The asymmetry from the design carries straight through here and is worth holding on to while
/// reading: <b>supplier balances read the ledger and never filter</b>, because voiding writes a
/// reversal row rather than hiding one. <b>Per-bill figures read documents and always filter on
/// <c>is_voided</c></b>, because a voided return sent nothing back and a voided payment settled
/// nothing. Same module, opposite rules.
/// </summary>
public sealed class PurchasingQueryService(IDbContextFactory<AppDbContext> factory)
{
    // ---- purchase register ----

    public async Task<PagedResult<PurchaseRow>> PurchasesAsync(
        PurchaseFilter filter,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        bool descending = true,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var today = DateOnly.FromDateTime(DateTime.Now);

        var query = db.Set<Purchase>().AsNoTracking().AsQueryable();

        if (!filter.IncludeVoided) query = query.Where(p => !p.IsVoided);
        if (filter.From is DateOnly from) query = query.Where(p => p.PurchaseDate >= from);
        if (filter.To is DateOnly to) query = query.Where(p => p.PurchaseDate <= to);
        if (filter.SupplierId is int supplierId) query = query.Where(p => p.SupplierId == supplierId);

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var search = filter.Search.Trim().ToLower();

            query = query.Where(p =>
                p.PurchaseNo.ToLower().Contains(search)
                || (p.SupplierInvoiceNo != null && p.SupplierInvoiceNo.ToLower().Contains(search))
                || p.Supplier.Name.ToLower().Contains(search));
        }

        var total = await query.CountAsync(ct);

        // Id is always the tie-break, so a page boundary can never drop or repeat a row when
        // twenty bills share a date.
        query = (sortBy, descending) switch
        {
            ("supplier", false) => query.OrderBy(p => p.Supplier.Name).ThenBy(p => p.Id),
            ("supplier", true) => query.OrderByDescending(p => p.Supplier.Name).ThenByDescending(p => p.Id),
            ("total", false) => query.OrderBy(p => p.TotalPaisa).ThenBy(p => p.Id),
            ("total", true) => query.OrderByDescending(p => p.TotalPaisa).ThenByDescending(p => p.Id),
            ("due", false) => query.OrderBy(p => p.DueDate).ThenBy(p => p.Id),
            ("due", true) => query.OrderByDescending(p => p.DueDate).ThenByDescending(p => p.Id),
            ("bill", false) => query.OrderBy(p => p.PurchaseNo),
            ("bill", true) => query.OrderByDescending(p => p.PurchaseNo),
            (_, false) => query.OrderBy(p => p.PurchaseDate).ThenBy(p => p.Id),
            _ => query.OrderByDescending(p => p.PurchaseDate).ThenByDescending(p => p.Id)
        };

        var rows = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(p => new
            {
                p.Id,
                p.PurchaseNo,
                p.PurchaseDate,
                p.DueDate,
                p.SupplierId,
                SupplierName = p.Supplier.Name,
                p.SupplierInvoiceNo,
                LocationName = p.StorageLocation.Name,
                LineCount = p.Lines.Count,
                p.TotalPaisa,
                p.IsVoided
            })
            .ToListAsync(ct);

        var mapped = await AttachBalancesAsync(db, rows.Select(r => new PurchaseRow(
            r.Id, r.PurchaseNo, r.PurchaseDate, r.DueDate, r.SupplierId, r.SupplierName,
            r.SupplierInvoiceNo, r.LocationName, r.LineCount, r.TotalPaisa, 0, 0, r.IsVoided)).ToList(), ct);

        // Status is computed, so filtering on it has to happen after the balances are attached.
        // It costs a page of over-fetch and keeps the definition in one place.
        if (filter.Status is PurchaseStatus status)
        {
            mapped = mapped.Where(r => r.Status(today) == status).ToList();
        }

        return new PagedResult<PurchaseRow>(mapped, total);
    }

    /// <summary>Totals under the filtered register, so the Owner never opens a report for them.</summary>
    public async Task<(int TotalPaisa, int SettledPaisa, int OutstandingPaisa)> PurchaseTotalsAsync(
        PurchaseFilter filter, CancellationToken ct = default)
    {
        var page = await PurchasesAsync(filter, page: 1, pageSize: int.MaxValue, ct: ct);

        return (
            page.Items.Where(p => !p.IsVoided).Sum(p => p.TotalPaisa),
            page.Items.Sum(p => p.SettledPaisa),
            page.Items.Sum(p => p.OutstandingPaisa));
    }

    // ---- purchase detail ----

    public async Task<PurchaseDetailView?> PurchaseAsync(int purchaseId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var purchase = await db.Set<Purchase>().AsNoTracking()
            .Include(p => p.Supplier)
            .Include(p => p.StorageLocation)
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Id == purchaseId, ct);

        if (purchase is null) return null;

        var returnedByLine = await PurchaseBalances.ReturnedQuantityByLineAsync(db, purchaseId, ct);
        var returnedPaisa = await PurchaseBalances.ReturnedPaisaAsync(db, purchaseId, ct);
        var settledPaisa = await PurchaseBalances.SettledPaisaAsync(db, purchaseId, ct);

        var header = new PurchaseRow(
            purchase.Id, purchase.PurchaseNo, purchase.PurchaseDate, purchase.DueDate,
            purchase.SupplierId, purchase.Supplier.Name, purchase.SupplierInvoiceNo,
            purchase.StorageLocation.Name, purchase.Lines.Count, purchase.TotalPaisa,
            returnedPaisa, settledPaisa, purchase.IsVoided);

        var lines = purchase.Lines
            .OrderBy(l => l.LineNo)
            .Select(l => new PurchaseLineRow(
                l.Id,
                l.InventoryItemId,
                l.ItemNameSnapshot,
                l.QuantityBase,
                l.QuantityEntered,
                l.EnteredUnitSnapshot,
                l.UnitsPerPurchaseSnapshot ?? 1m,
                l.LineTotalPaisa,
                l.UnitCostPerBasePaisa,
                l.ExpiryDate,
                l.BatchCode,
                returnedByLine.GetValueOrDefault(l.Id),
                l.Notes))
            .ToList();

        var returns = await db.Set<PurchaseReturn>().AsNoTracking()
            .Where(r => r.PurchaseId == purchaseId)
            .OrderByDescending(r => r.ReturnDate)
            .Select(r => new LinkedDocumentRow(
                r.Id, r.ReturnNo, r.ReturnDate, r.TotalPaisa, r.IsVoided, r.Reason))
            .ToListAsync(ct);

        // Allocations are deleted when a payment is voided, so anything still pointing here is
        // live by construction — no filter needed and none written.
        var payments = await db.Set<PaymentAllocation>().AsNoTracking()
            .Where(a => a.PurchaseId == purchaseId)
            .OrderByDescending(a => a.SupplierPayment.PaymentDate)
            .Select(a => new LinkedDocumentRow(
                a.SupplierPaymentId,
                a.SupplierPayment.PaymentNo,
                a.SupplierPayment.PaymentDate,
                a.AmountPaisa,
                a.SupplierPayment.IsVoided,
                a.SupplierPayment.Method.ToString()))
            .ToListAsync(ct);

        var names = await ResolveNamesAsync(
            db, [purchase.CreatedByUserId, purchase.VoidedByUserId], ct);

        return new PurchaseDetailView(
            header, lines, returns, payments,
            purchase.Notes,
            names.GetValueOrDefault(purchase.CreatedByUserId, ""),
            purchase.CreatedAtUtc,
            purchase.VoidReason,
            purchase.VoidedByUserId is null ? null : names.GetValueOrDefault(purchase.VoidedByUserId),
            purchase.SubtotalPaisa,
            purchase.DiscountPaisa,
            purchase.TaxType,
            purchase.TaxRate,
            purchase.TaxMode,
            purchase.TaxPaisa,
            purchase.OtherChargesPaisa);
    }

    // ---- suppliers ----

    /// <summary>
    /// The supplier list, sorted by what is owed — because the largest debt is the reason the
    /// Owner opened the page.
    /// </summary>
    public async Task<List<SupplierRow>> SuppliersAsync(
        bool includeInactive = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var today = DateOnly.FromDateTime(DateTime.Now);

        var suppliers = await db.Set<Supplier>().AsNoTracking()
            .Where(s => includeInactive || s.IsActive)
            .Select(s => new { s.Id, s.Name, s.Phone, s.CreditDays, s.IsActive })
            .ToListAsync(ct);

        if (suppliers.Count == 0) return [];

        var balances = await SupplierLedgerService.BalancesAsync(db, ct);

        var lastPurchase = await db.Set<Purchase>().AsNoTracking()
            .Where(p => !p.IsVoided)
            .GroupBy(p => p.SupplierId)
            .Select(g => new { SupplierId = g.Key, Date = g.Max(p => p.PurchaseDate) })
            .ToDictionaryAsync(x => x.SupplierId, x => x.Date, ct);

        var lastPayment = await db.Set<SupplierPayment>().AsNoTracking()
            .Where(p => !p.IsVoided)
            .GroupBy(p => p.SupplierId)
            .Select(g => new { SupplierId = g.Key, Date = g.Max(p => p.PaymentDate) })
            .ToDictionaryAsync(x => x.SupplierId, x => x.Date, ct);

        var overdue = await OverdueBySupplierAsync(db, today, ct);

        return suppliers
            .Select(s => new SupplierRow(
                s.Id, s.Name, s.Phone, s.CreditDays, s.IsActive,
                balances.GetValueOrDefault(s.Id),
                overdue.GetValueOrDefault(s.Id),
                lastPurchase.TryGetValue(s.Id, out var bought) ? bought : null,
                lastPayment.TryGetValue(s.Id, out var paid) ? paid : null))
            .OrderByDescending(s => s.BalancePaisa)
            .ThenBy(s => s.Name)
            .ToList();
    }

    /// <summary>
    /// The khata: every entry in date order, with the balance as it stood after each.
    ///
    /// The running balance is computed here rather than stored, because documents are backdated
    /// and a stored figure would be right in posting order and wrong in the order the Owner
    /// reads. Ordered by <c>(entry_date, id)</c> so a bill entered late still lands on its own
    /// date and the column stays monotonic.
    /// </summary>
    public async Task<List<StatementRow>> StatementAsync(
        int supplierId, DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var entries = await db.Set<SupplierLedgerEntry>().AsNoTracking()
            .Where(e => e.SupplierId == supplierId)
            .OrderBy(e => e.EntryDate)
            .ThenBy(e => e.Id)
            .Select(e => new
            {
                e.Id,
                e.EntryDate,
                e.EntryType,
                e.AmountPaisa,
                e.Notes,
                e.ReversesEntryId,
                DocumentNo =
                    e.Purchase != null ? e.Purchase.PurchaseNo
                    : e.PurchaseReturn != null ? e.PurchaseReturn.ReturnNo
                    : e.SupplierPayment != null ? e.SupplierPayment.PaymentNo
                    : null
            })
            .ToListAsync(ct);

        var rows = new List<StatementRow>(entries.Count);
        var running = 0;

        foreach (var entry in entries)
        {
            // Accumulated over everything, then filtered for display. A statement for one month
            // has to open with the balance carried into it, not with zero.
            running += entry.AmountPaisa;

            if (from is not null && entry.EntryDate < from) continue;
            if (to is not null && entry.EntryDate > to) continue;

            rows.Add(new StatementRow(
                entry.Id, entry.EntryDate, entry.EntryType, entry.AmountPaisa, running,
                entry.DocumentNo, entry.Notes, entry.ReversesEntryId is not null));
        }

        return rows;
    }

    /// <summary>Open bills for one supplier, oldest first. Also the payment form's pre-fill.</summary>
    public async Task<List<OutstandingBill>> OutstandingAsync(
        int supplierId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await PurchaseBalances.OutstandingForSupplierAsync(db, supplierId, ct);
    }

    // ---- payments and returns ----

    public async Task<PagedResult<PaymentRow>> PaymentsAsync(
        PaymentFilter filter,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        bool descending = true,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<SupplierPayment>().AsNoTracking().AsQueryable();

        if (!filter.IncludeVoided) query = query.Where(p => !p.IsVoided);
        if (filter.From is DateOnly from) query = query.Where(p => p.PaymentDate >= from);
        if (filter.To is DateOnly to) query = query.Where(p => p.PaymentDate <= to);
        if (filter.SupplierId is int supplierId) query = query.Where(p => p.SupplierId == supplierId);
        if (filter.Direction is PaymentDirection dir) query = query.Where(p => p.Direction == dir);
        if (filter.Method is PaymentMethod method) query = query.Where(p => p.Method == method);

        var total = await query.CountAsync(ct);

        query = (sortBy, descending) switch
        {
            ("supplier", false) => query.OrderBy(p => p.Supplier.Name).ThenBy(p => p.Id),
            ("supplier", true) => query.OrderByDescending(p => p.Supplier.Name).ThenByDescending(p => p.Id),
            ("amount", false) => query.OrderBy(p => p.AmountPaisa).ThenBy(p => p.Id),
            ("amount", true) => query.OrderByDescending(p => p.AmountPaisa).ThenByDescending(p => p.Id),
            ("method", false) => query.OrderBy(p => p.Method).ThenBy(p => p.Id),
            ("method", true) => query.OrderByDescending(p => p.Method).ThenByDescending(p => p.Id),
            ("payment", false) => query.OrderBy(p => p.PaymentNo),
            ("payment", true) => query.OrderByDescending(p => p.PaymentNo),
            (_, false) => query.OrderBy(p => p.PaymentDate).ThenBy(p => p.Id),
            _ => query.OrderByDescending(p => p.PaymentDate).ThenByDescending(p => p.Id)
        };

        var rows = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(p => new PaymentRow(
                p.Id,
                p.PaymentNo,
                p.PaymentDate,
                p.SupplierId,
                p.Supplier.Name,
                p.Direction,
                p.AmountPaisa,
                p.Method,
                p.Reference,
                p.Allocations.Sum(a => (int?)a.AmountPaisa) ?? 0,
                p.IsVoided))
            .ToListAsync(ct);

        return new PagedResult<PaymentRow>(rows, total);
    }

    public async Task<PagedResult<ReturnRow>> ReturnsAsync(
        DateOnly? from = null,
        DateOnly? to = null,
        int? supplierId = null,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        bool descending = true,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<PurchaseReturn>().AsNoTracking().AsQueryable();

        if (from is DateOnly f) query = query.Where(r => r.ReturnDate >= f);
        if (to is DateOnly t) query = query.Where(r => r.ReturnDate <= t);
        if (supplierId is int id) query = query.Where(r => r.Purchase.SupplierId == id);

        var total = await query.CountAsync(ct);

        query = (sortBy, descending) switch
        {
            ("supplier", false) => query.OrderBy(r => r.Purchase.Supplier.Name).ThenBy(r => r.Id),
            ("supplier", true) => query.OrderByDescending(r => r.Purchase.Supplier.Name).ThenByDescending(r => r.Id),
            ("credit", false) => query.OrderBy(r => r.TotalPaisa).ThenBy(r => r.Id),
            ("credit", true) => query.OrderByDescending(r => r.TotalPaisa).ThenByDescending(r => r.Id),
            ("bill", false) => query.OrderBy(r => r.Purchase.PurchaseNo),
            ("bill", true) => query.OrderByDescending(r => r.Purchase.PurchaseNo),
            (_, false) => query.OrderBy(r => r.ReturnDate).ThenBy(r => r.Id),
            _ => query.OrderByDescending(r => r.ReturnDate).ThenByDescending(r => r.Id)
        };

        var rows = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new ReturnRow(
                r.Id,
                r.ReturnNo,
                r.ReturnDate,
                r.PurchaseId,
                r.Purchase.PurchaseNo,
                r.Purchase.SupplierId,
                r.Purchase.Supplier.Name,
                r.TotalPaisa,
                r.Reason,
                r.IsVoided))
            .ToListAsync(ct);

        return new PagedResult<ReturnRow>(rows, total);
    }

    // ---- reports and overview ----

    /// <summary>
    /// Payables aging, bucketed by how far past due each open bill is.
    ///
    /// A bill with no due date counts as current: the Owner never agreed a date, so nothing is
    /// late yet. Buckets are by bill, then summed per supplier, because "Ali Traders is 20 days
    /// late" is meaningless when three of his five bills are current.
    /// </summary>
    public async Task<List<AgingRow>> PayablesAgingAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var today = DateOnly.FromDateTime(DateTime.Now);

        var suppliers = await db.Set<Supplier>().AsNoTracking()
            .Select(s => new { s.Id, s.Name })
            .ToDictionaryAsync(s => s.Id, s => s.Name, ct);

        var rows = new List<AgingRow>();

        foreach (var (supplierId, name) in suppliers)
        {
            var bills = await PurchaseBalances.OutstandingForSupplierAsync(db, supplierId, ct);
            if (bills.Count == 0) continue;

            var current = 0;
            var d15 = 0;
            var d30 = 0;
            var over = 0;

            foreach (var bill in bills)
            {
                var days = bill.DueDate is null ? 0 : today.DayNumber - bill.DueDate.Value.DayNumber;

                if (days <= 0) current += bill.OutstandingPaisa;
                else if (days <= 15) d15 += bill.OutstandingPaisa;
                else if (days <= 30) d30 += bill.OutstandingPaisa;
                else over += bill.OutstandingPaisa;
            }

            rows.Add(new AgingRow(supplierId, name, current, d15, d30, over));
        }

        return rows.OrderByDescending(r => r.TotalPaisa).ToList();
    }

    public async Task<PurchasingSummary> SummaryAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var monthStart = new DateOnly(today.Year, today.Month, 1);

        // Payables from the ledger, not from open bills: an on-account payment reduces what is
        // owed without settling any particular bill, and only the ledger knows that.
        var balances = await SupplierLedgerService.BalancesAsync(db, ct);
        var payable = balances.Values.Where(b => b > 0).Sum();

        var overdueBills = 0;
        var overduePaisa = 0;

        foreach (var supplierId in balances.Keys)
        {
            var bills = await PurchaseBalances.OutstandingForSupplierAsync(db, supplierId, ct);

            foreach (var bill in bills.Where(b => b.IsOverdue(today)))
            {
                overdueBills++;
                overduePaisa += bill.OutstandingPaisa;
            }
        }

        var bought = await db.Set<Purchase>().AsNoTracking()
            .Where(p => !p.IsVoided && p.PurchaseDate >= monthStart)
            .Select(p => p.TotalPaisa)
            .SumAsync(ct);

        var purchaseCount = await db.Set<Purchase>().AsNoTracking()
            .CountAsync(p => !p.IsVoided && p.PurchaseDate >= monthStart, ct);

        // Net of refunds received, so the card answers "how much cash actually went out".
        var paid = await db.Set<SupplierPayment>().AsNoTracking()
            .Where(p => !p.IsVoided && p.PaymentDate >= monthStart)
            .Select(p => p.Direction == PaymentDirection.Paid ? p.AmountPaisa : -p.AmountPaisa)
            .SumAsync(ct);

        var supplierCount = await db.Set<Supplier>().AsNoTracking().CountAsync(s => s.IsActive, ct);

        return new PurchasingSummary(
            payable, overduePaisa, overdueBills, supplierCount, bought, purchaseCount, paid);
    }

    // ---- helpers ----

    /// <summary>
    /// Fills in returned and settled for a page of rows in two queries rather than two per row.
    /// </summary>
    private static async Task<List<PurchaseRow>> AttachBalancesAsync(
        AppDbContext db, List<PurchaseRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return rows;

        var ids = rows.Select(r => r.Id).ToList();

        var returned = await db.Set<PurchaseReturnLine>().AsNoTracking()
            .Where(l => ids.Contains(l.PurchaseReturn.PurchaseId) && !l.PurchaseReturn.IsVoided)
            .GroupBy(l => l.PurchaseReturn.PurchaseId)
            .Select(g => new { PurchaseId = g.Key, Paisa = g.Sum(l => l.LineTotalPaisa) })
            .ToDictionaryAsync(x => x.PurchaseId, x => x.Paisa, ct);

        var settled = await db.Set<PaymentAllocation>().AsNoTracking()
            .Where(a => ids.Contains(a.PurchaseId) && !a.SupplierPayment.IsVoided)
            .GroupBy(a => a.PurchaseId)
            .Select(g => new { PurchaseId = g.Key, Paisa = g.Sum(a => a.AmountPaisa) })
            .ToDictionaryAsync(x => x.PurchaseId, x => x.Paisa, ct);

        return rows
            .Select(r => r with
            {
                ReturnedPaisa = returned.GetValueOrDefault(r.Id),
                SettledPaisa = settled.GetValueOrDefault(r.Id)
            })
            .ToList();
    }

    private static async Task<Dictionary<int, int>> OverdueBySupplierAsync(
        AppDbContext db, DateOnly today, CancellationToken ct)
    {
        var supplierIds = await db.Set<Purchase>().AsNoTracking()
            .Where(p => !p.IsVoided && p.DueDate != null && p.DueDate < today)
            .Select(p => p.SupplierId)
            .Distinct()
            .ToListAsync(ct);

        var result = new Dictionary<int, int>();

        foreach (var supplierId in supplierIds)
        {
            var bills = await PurchaseBalances.OutstandingForSupplierAsync(db, supplierId, ct);
            var overdue = bills.Where(b => b.IsOverdue(today)).Sum(b => b.OutstandingPaisa);

            if (overdue > 0) result[supplierId] = overdue;
        }

        return result;
    }

    private static async Task<Dictionary<string, string>> ResolveNamesAsync(
        AppDbContext db, IEnumerable<string?> userIds, CancellationToken ct)
    {
        var ids = userIds.Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();

        if (ids.Count == 0) return [];

        return await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
    }
}
using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>What is still owed on one bill. The row the payment form allocates against.</summary>
public sealed record OutstandingBill(
    int PurchaseId,
    string PurchaseNo,
    DateOnly PurchaseDate,
    DateOnly? DueDate,
    int TotalPaisa,
    int ReturnedPaisa,
    int SettledPaisa,
    int OutstandingPaisa)
{
    public bool IsOverdue(DateOnly today) => DueDate is not null && DueDate < today;
}

/// <summary>
/// The per-document money figures, defined once so four screens cannot drift apart:
///
/// <code>
/// outstanding = total - returned - settled
/// </code>
///
/// Note the asymmetry with <c>SupplierLedgerService.BalanceAsync</c>, and keep it. A supplier's
/// balance reads a ledger, so it never filters on anything — voiding writes a reversal row
/// rather than hiding one. These figures read *documents*, so they always filter on
/// <c>is_voided</c>: a voided return did not send goods back, and a voided payment did not
/// settle anything.
///
/// Nothing here is stored on <c>purchase</c>. A cached "paid" flag is a number that can silently
/// disagree with the rows it was derived from, and this arithmetic is three sums.
/// </summary>
public static class PurchaseBalances
{
    /// <summary>Value of goods sent back on non-voided returns.</summary>
    public static async Task<int> ReturnedPaisaAsync(
        AppDbContext db, int purchaseId, CancellationToken ct = default) =>
        await db.Set<PurchaseReturnLine>().AsNoTracking()
            .Where(l => l.PurchaseReturn.PurchaseId == purchaseId && !l.PurchaseReturn.IsVoided)
            .SumAsync(l => l.LineTotalPaisa, ct);

    /// <summary>Money allocated to this bill by non-voided payments.</summary>
    public static async Task<int> SettledPaisaAsync(
        AppDbContext db, int purchaseId, CancellationToken ct = default) =>
        await db.Set<PaymentAllocation>().AsNoTracking()
            .Where(a => a.PurchaseId == purchaseId && !a.SupplierPayment.IsVoided)
            .SumAsync(a => a.AmountPaisa, ct);

    /// <summary>
    /// What is still owed on one bill. Zero for a voided purchase — it owes nothing, whatever
    /// was allocated to it before the void.
    /// </summary>
    public static async Task<int> OutstandingAsync(
        AppDbContext db, int purchaseId, CancellationToken ct = default)
    {
        var purchase = await db.Set<Purchase>().AsNoTracking()
            .Where(p => p.Id == purchaseId)
            .Select(p => new { p.TotalPaisa, p.IsVoided })
            .FirstOrDefaultAsync(ct);

        if (purchase is null || purchase.IsVoided) return 0;

        var returned = await ReturnedPaisaAsync(db, purchaseId, ct);
        var settled = await SettledPaisaAsync(db, purchaseId, ct);

        // Clamped: an over-allocation should never render as a negative amount owed, and the
        // service layer already refuses to create one.
        return Math.Max(purchase.TotalPaisa - returned - settled, 0);
    }

    /// <summary>
    /// Every bill this supplier still owes on, oldest first.
    ///
    /// Oldest first is not a display preference — it is the auto-allocation order. A payment
    /// walks this list and settles down it until the money runs out, which is what makes
    /// "paid Rs 20,000 to Ali Traders" three taps instead of a matching exercise.
    ///
    /// Three queries and a join in memory rather than one clever grouped query: a restaurant has
    /// tens of open bills per supplier, and this shape stays readable when the aging report needs
    /// the same rows.
    /// </summary>
    public static async Task<List<OutstandingBill>> OutstandingForSupplierAsync(
        AppDbContext db, int supplierId, CancellationToken ct = default)
    {
        var purchases = await db.Set<Purchase>().AsNoTracking()
            .Where(p => p.SupplierId == supplierId && !p.IsVoided)
            .OrderBy(p => p.PurchaseDate)
            .ThenBy(p => p.Id)
            .Select(p => new
            {
                p.Id,
                p.PurchaseNo,
                p.PurchaseDate,
                p.DueDate,
                p.TotalPaisa
            })
            .ToListAsync(ct);

        if (purchases.Count == 0) return [];

        var ids = purchases.Select(p => p.Id).ToList();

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

        return purchases
            .Select(p =>
            {
                var back = returned.GetValueOrDefault(p.Id);
                var paid = settled.GetValueOrDefault(p.Id);

                return new OutstandingBill(
                    p.Id, p.PurchaseNo, p.PurchaseDate, p.DueDate,
                    p.TotalPaisa, back, paid,
                    Math.Max(p.TotalPaisa - back - paid, 0));
            })
            .Where(b => b.OutstandingPaisa > 0)
            .ToList();
    }

    /// <summary>
    /// How much of a purchase line has already gone back, across non-voided returns.
    ///
    /// The cap on a new return line: you cannot send back more than arrived, and a voided return
    /// sent nothing back at all.
    /// </summary>
    public static async Task<Dictionary<int, decimal>> ReturnedQuantityByLineAsync(
        AppDbContext db, int purchaseId, CancellationToken ct = default) =>
        await db.Set<PurchaseReturnLine>().AsNoTracking()
            .Where(l => l.PurchaseReturn.PurchaseId == purchaseId && !l.PurchaseReturn.IsVoided)
            .GroupBy(l => l.PurchaseLineId)
            .Select(g => new { LineId = g.Key, Quantity = g.Sum(l => l.QuantityBase) })
            .ToDictionaryAsync(x => x.LineId, x => x.Quantity, ct);
}
using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>One bill this payment settles, and by how much.</summary>
public sealed record AllocationDraft(int PurchaseId, int AmountPaisa);

/// <summary>
/// A payment about to be recorded.
///
/// <see cref="Allocations"/> has three meanings and they are all different:
/// <c>null</c> means "work it out oldest first", an empty list means "deliberately on account",
/// and a populated list means the Owner picked the bills himself.
/// </summary>
public sealed record PaymentDraft(
    int SupplierId,
    DateOnly PaymentDate,
    PaymentDirection Direction,
    int AmountPaisa,
    PaymentMethod Method)
{
    public string? Reference { get; init; }
    public string? Notes { get; init; }
    public IReadOnlyList<AllocationDraft>? Allocations { get; init; }
}

/// <summary>
/// Money moving between the restaurant and a supplier, and which bills it settles.
///
/// Auto-allocation is the difference between a system the Owner uses and one he does not.
/// Without it every payment is a matching exercise; with it, "paid Rs 20,000 to Ali Traders" is
/// three taps and the bills go green by themselves. He can still override it, and anything left
/// over is on account rather than an unexplained remainder.
///
/// Allocations are linkage, not money. The money is the payment document and its ledger entry —
/// which is why voiding deletes the allocation rows outright while the ledger keeps both the
/// original entry and its reversal. Every per-bill figure then recomputes correctly with no
/// filter, and there is no third state to reason about.
/// </summary>
public sealed class SupplierPaymentService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    SupplierLedgerService ledger,
    ILogger<SupplierPaymentService> logger)
{
    // ---- recording ----

    /// <summary>Standalone entry point: owns its context and transaction.</summary>
    public async Task<(OperationResult Result, int PaymentId)> RecordAsync(
        PaymentDraft draft, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return (OwnerOnly, 0);

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var (result, payment) = await RecordAsync(db, draft, userId, ct);
        if (!result.Succeeded) return (result, 0);

        await tx.CommitAsync(ct);
        return (OperationResult.Success, payment!.Id);
    }

    /// <summary>
    /// Composable: runs inside the caller's transaction, so a purchase marked "paid in full now"
    /// writes its bill, its stock, its ledger entry and this payment in one commit.
    /// </summary>
    public async Task<(OperationResult Result, SupplierPayment? Payment)> RecordAsync(
        AppDbContext db, PaymentDraft draft, string userId, CancellationToken ct = default)
    {
        if (draft.AmountPaisa <= 0)
        {
            return (OperationResult.Fail("BadAmount", "Enter an amount above zero."), null);
        }

        var supplier = await db.Set<Supplier>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == draft.SupplierId, ct);

        if (supplier is null) return (SupplierNotFound, null);

        // A refund coming back relates to a return, not to a bill. Letting it allocate would
        // mean a payment that both owes and settles, which no report could read.
        if (draft.Direction == PaymentDirection.Received && draft.Allocations is { Count: > 0 })
        {
            return (OperationResult.Fail(
                "RefundAllocation", "A refund can't be applied to a bill. Record the return instead."), null);
        }

        var payment = new SupplierPayment
        {
            PaymentNo = await DocumentNumbers.NextPaymentNoAsync(db, ct),
            SupplierId = draft.SupplierId,
            PaymentDate = draft.PaymentDate,
            Direction = draft.Direction,
            AmountPaisa = draft.AmountPaisa,
            Method = draft.Method,
            Reference = Clean(draft.Reference),
            Notes = Clean(draft.Notes),
            CreatedByUserId = userId,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.Set<SupplierPayment>().Add(payment);
        await db.SaveChangesAsync(ct);

        if (draft.Direction == PaymentDirection.Paid)
        {
            var allocations = draft.Allocations is null
                ? await SuggestAllocationsAsync(db, draft.SupplierId, draft.AmountPaisa, ct)
                : draft.Allocations;

            var applied = await ApplyAllocationsAsync(db, payment, allocations, ct);
            if (!applied.Succeeded) return (applied, null);
        }

        // Positive means we owe more. Paying reduces the debt; a refund received increases it.
        var signed = draft.Direction == PaymentDirection.Paid
            ? -draft.AmountPaisa
            : draft.AmountPaisa;

        var (written, _) = await ledger.WriteAsync(db, new LedgerEntry(
            draft.SupplierId, draft.PaymentDate, SupplierLedgerEntryType.Payment, signed)
        {
            SupplierPaymentId = payment.Id,
            Notes = payment.PaymentNo
        }, userId, ct);

        return written.Succeeded
            ? (OperationResult.Success, payment)
            : (written, null);
    }

    /// <summary>
    /// What the payment form pre-fills: this supplier's open bills, oldest first, settled down
    /// the list until the money runs out. Anything left over is on account.
    ///
    /// Pure read — the UI calls this as the Owner types the amount, and nothing is written until
    /// he saves.
    /// </summary>
    public async Task<List<AllocationDraft>> SuggestAllocationsAsync(
        int supplierId, int amountPaisa, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await SuggestAllocationsAsync(db, supplierId, amountPaisa, ct);
    }

    private static async Task<List<AllocationDraft>> SuggestAllocationsAsync(
        AppDbContext db, int supplierId, int amountPaisa, CancellationToken ct)
    {
        var bills = await PurchaseBalances.OutstandingForSupplierAsync(db, supplierId, ct);

        var suggestions = new List<AllocationDraft>();
        var remaining = amountPaisa;

        foreach (var bill in bills)
        {
            if (remaining <= 0) break;

            var take = Math.Min(bill.OutstandingPaisa, remaining);
            suggestions.Add(new AllocationDraft(bill.PurchaseId, take));
            remaining -= take;
        }

        return suggestions;
    }

    /// <summary>
    /// Points money already paid at a bill that has just been recorded.
    ///
    /// The case: the Owner is Rs 8,000 in advance with a supplier and buys Rs 5,000 of goods.
    /// The ledger already handles it — a balance is a SUM over every entry, so the advance
    /// correctly falls to Rs 3,000 the moment the purchase is written. What is missing is the
    /// linkage: nothing points that earlier payment at this bill, so the bill reads unpaid
    /// forever even though it has been covered.
    ///
    /// So this writes allocation rows and nothing else. No payment, no ledger entry, no money
    /// invented — allocations are linkage, and the cash went across before this bill existed.
    /// A Rs 10,000 purchase against Rs 8,000 of credit allocates 8,000 and leaves 2,000 owing,
    /// which is what both the bill and the balance already say.
    ///
    /// Runs inside the caller's transaction.
    /// </summary>
    /// <returns>How much was applied. Zero when there is no unapplied money.</returns>
    public static async Task<int> ApplyAvailableCreditAsync(
        AppDbContext db, int purchaseId, CancellationToken ct = default)
    {
        var purchase = await db.Set<Purchase>().AsNoTracking()
            .Where(p => p.Id == purchaseId)
            .Select(p => new { p.SupplierId, p.IsVoided })
            .FirstOrDefaultAsync(ct);

        if (purchase is null || purchase.IsVoided) return 0;

        var outstanding = await PurchaseBalances.OutstandingAsync(db, purchaseId, ct);
        if (outstanding <= 0) return 0;

        // Oldest first, the same order a new payment settles in.
        var payments = await db.Set<SupplierPayment>().AsNoTracking()
            .Where(p => p.SupplierId == purchase.SupplierId
                        && !p.IsVoided
                        && p.Direction == PaymentDirection.Paid)
            .OrderBy(p => p.PaymentDate)
            .ThenBy(p => p.Id)
            .Select(p => new
            {
                p.Id,
                p.AmountPaisa,
                Allocated = p.Allocations.Sum(a => (int?)a.AmountPaisa) ?? 0
            })
            .ToListAsync(ct);

        var remaining = outstanding;
        var applied = 0;

        foreach (var payment in payments)
        {
            if (remaining <= 0) break;

            var spare = payment.AmountPaisa - payment.Allocated;
            if (spare <= 0) continue;

            var take = Math.Min(spare, remaining);

            db.Set<PaymentAllocation>().Add(new PaymentAllocation
            {
                SupplierPaymentId = payment.Id,
                PurchaseId = purchaseId,
                AmountPaisa = take
            });

            remaining -= take;
            applied += take;
        }

        if (applied > 0) await db.SaveChangesAsync(ct);

        return applied;
    }

    // ---- voiding ----

    /// <summary>
    /// Un-says a payment. No guard beyond not already being voided: money that did not actually
    /// change hands can always be taken back, whatever has happened since.
    ///
    /// The bills it had settled return to outstanding on their own, because outstanding is
    /// derived from the allocation rows this deletes.
    /// </summary>
    public async Task<OperationResult> VoidAsync(
        int paymentId, string? reason = null, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var payment = await db.Set<SupplierPayment>().FirstOrDefaultAsync(p => p.Id == paymentId, ct);

        if (payment is null)
        {
            return OperationResult.Fail("NotFound", "That payment no longer exists.");
        }

        if (payment.IsVoided) return OperationResult.Success;

        var now = DateTime.UtcNow;

        // Deleted, not flagged. These rows are linkage; keeping them would mean every per-bill
        // figure had to remember to filter on the parent payment's void flag.
        await db.Set<PaymentAllocation>()
            .Where(a => a.SupplierPaymentId == paymentId)
            .ExecuteDeleteAsync(ct);

        var reversed = await ledger.ReverseForPaymentAsync(
            db, paymentId, DateOnly.FromDateTime(DateTime.Now), userId, ct);

        if (!reversed.Succeeded) return reversed;

        payment.IsVoided = true;
        payment.VoidedAtUtc = now;
        payment.VoidedByUserId = userId;
        payment.VoidReason = Clean(reason);

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return OperationResult.Success;
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Failed to void payment {PaymentId}", paymentId);
            return OperationResult.Fail("VoidFailed", "Couldn't void that payment. Try again.");
        }
    }

    /// <summary>
    /// Frees allocations pointing at one purchase, without touching the payments themselves.
    ///
    /// Called when a purchase is voided. The money changed hands and stays real — it simply
    /// becomes on-account credit against that supplier instead of settling a bill that no longer
    /// exists. A wrong bill does not make a right payment wrong.
    /// </summary>
    public static async Task<int> ReleaseAllocationsForPurchaseAsync(
        AppDbContext db, int purchaseId, CancellationToken ct = default) =>
        await db.Set<PaymentAllocation>()
            .Where(a => a.PurchaseId == purchaseId)
            .ExecuteDeleteAsync(ct);

    // ---- editing ----

    /// <summary>The only fields a saved payment will give up. Everything else is void and re-enter.</summary>
    public async Task<OperationResult> UpdateDetailsAsync(
        int paymentId, string? reference, string? notes, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var payment = await db.Set<SupplierPayment>().FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        if (payment is null) return OperationResult.Fail("NotFound", "That payment no longer exists.");

        payment.Reference = Clean(reference);
        payment.Notes = Clean(notes);
        payment.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return OperationResult.Success;
    }

    // ---- helpers ----

    /// <summary>
    /// Writes the allocation rows, refusing anything that would over-settle.
    ///
    /// Both caps are checked at save time rather than trusted from the form: the Owner may have
    /// had the payment screen open while another bill was being paid, and an allocation larger
    /// than what a bill still owes would make that bill read as over-paid forever.
    /// </summary>
    private static async Task<OperationResult> ApplyAllocationsAsync(
        AppDbContext db,
        SupplierPayment payment,
        IReadOnlyList<AllocationDraft> allocations,
        CancellationToken ct)
    {
        if (allocations.Count == 0) return OperationResult.Success;   // on account, deliberately

        if (allocations.Any(a => a.AmountPaisa <= 0))
        {
            return OperationResult.Fail("BadAllocation", "An allocation must be above zero.");
        }

        if (allocations.Select(a => a.PurchaseId).Distinct().Count() != allocations.Count)
        {
            return OperationResult.Fail("DuplicateAllocation", "That bill is listed twice.");
        }

        var total = allocations.Sum(a => a.AmountPaisa);

        if (total > payment.AmountPaisa)
        {
            return OperationResult.Fail(
                "OverAllocated", "You've applied more than the payment amount. Reduce one of the bills.");
        }

        var ids = allocations.Select(a => a.PurchaseId).ToList();

        var purchases = await db.Set<Purchase>().AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.PurchaseNo, p.SupplierId, p.IsVoided })
            .ToDictionaryAsync(p => p.Id, ct);

        foreach (var allocation in allocations)
        {
            if (!purchases.TryGetValue(allocation.PurchaseId, out var purchase))
            {
                return OperationResult.Fail("BillNotFound", "One of those bills no longer exists.");
            }

            if (purchase.IsVoided)
            {
                return OperationResult.Fail(
                    "BillVoided", $"{purchase.PurchaseNo} has been voided. Refresh and try again.");
            }

            if (purchase.SupplierId != payment.SupplierId)
            {
                return OperationResult.Fail(
                    "WrongSupplier", $"{purchase.PurchaseNo} belongs to a different supplier.");
            }

            var outstanding = await PurchaseBalances.OutstandingAsync(db, allocation.PurchaseId, ct);

            if (allocation.AmountPaisa > outstanding)
            {
                return OperationResult.Fail(
                    "OverAllocated",
                    $"{purchase.PurchaseNo} only has {Money(outstanding)} left owing.");
            }

            db.Set<PaymentAllocation>().Add(new PaymentAllocation
            {
                SupplierPaymentId = payment.Id,
                PurchaseId = allocation.PurchaseId,
                AmountPaisa = allocation.AmountPaisa
            });
        }

        await db.SaveChangesAsync(ct);
        return OperationResult.Success;
    }

    private static string Money(int paisa) => $"Rs {paisa / 100m:N0}";

    private static OperationResult OwnerOnly =>
        OperationResult.Fail("Forbidden", "Only the owner can record payments.");

    private static OperationResult SupplierNotFound =>
        OperationResult.Fail("SupplierNotFound", "That supplier no longer exists. Refresh the page.");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
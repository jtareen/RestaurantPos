using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>
/// One row to write to the money ledger.
///
/// <see cref="AmountPaisa"/> is signed, never zero, and positive means the restaurant owes the
/// supplier more. A purchase is positive; a payment we made is negative; a return is negative;
/// a refund we received is positive.
/// </summary>
public sealed record LedgerEntry(
    int SupplierId,
    DateOnly EntryDate,
    SupplierLedgerEntryType EntryType,
    int AmountPaisa)
{
    public int? PurchaseId { get; init; }
    public int? PurchaseReturnId { get; init; }
    public int? SupplierPaymentId { get; init; }

    /// <summary>Set only by <see cref="SupplierLedgerService.ReverseAsync"/>.</summary>
    public int? ReversesEntryId { get; init; }

    public string? Notes { get; init; }
}

/// <summary>
/// The only class that writes <c>supplier_ledger_entry</c>.
///
/// The ledger is append-only and is never filtered when read. A supplier's balance is
/// <c>SUM(amount_paisa)</c> with no exclusions — no <c>WHERE NOT is_voided</c>, no date cutoff,
/// nothing. Voiding a document writes a reversal row here instead of hiding one, precisely so
/// that no query has to remember a filter, because a query that has to remember one will
/// eventually forget.
///
/// Note what is deliberately absent compared with <c>StockService</c>: no row lock, and no
/// running balance column. Stock needs both because a physical trail only makes sense in the
/// order it happened. Money here does not: documents are backdated freely, so the current
/// balance is an order-independent sum that cannot drift, and the running balance on a statement
/// is computed in the query ordered by <c>(entry_date, id)</c>.
/// </summary>
public sealed class SupplierLedgerService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    ILogger<SupplierLedgerService> logger)
{
    // ---- the core primitive ----

    /// <summary>
    /// Writes one ledger row inside the caller's transaction. Every document service calls this
    /// and nothing writes the table directly.
    /// </summary>
    public async Task<(OperationResult Result, SupplierLedgerEntry? Entry)> WriteAsync(
        AppDbContext db, LedgerEntry entry, string userId, CancellationToken ct = default)
    {
        var shape = ValidateShape(entry);
        if (shape is not null) return (shape, null);

        var row = new SupplierLedgerEntry
        {
            SupplierId = entry.SupplierId,
            EntryDate = entry.EntryDate,
            EntryType = entry.EntryType,
            AmountPaisa = entry.AmountPaisa,
            PurchaseId = entry.PurchaseId,
            PurchaseReturnId = entry.PurchaseReturnId,
            SupplierPaymentId = entry.SupplierPaymentId,
            ReversesEntryId = entry.ReversesEntryId,
            Notes = Clean(entry.Notes),
            CreatedByUserId = userId,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.Set<SupplierLedgerEntry>().Add(row);

        try
        {
            await db.SaveChangesAsync(ct);
            return (OperationResult.Success, row);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex,
                "Failed to write {Type} ledger entry for supplier {SupplierId}",
                entry.EntryType, entry.SupplierId);

            return (OperationResult.Fail(
                "LedgerFailed", "Couldn't record that against the supplier's account. Try again."), null);
        }
    }

    /// <summary>
    /// Undoes an entry by writing its opposite, never by deleting it.
    ///
    /// Dated the day of the void rather than the day of the original, so a statement reads as
    /// what actually happened: the bill went on in March, the correction came off in September.
    /// The unique index on <c>reverses_entry_id</c> means an entry can be reversed once, so
    /// double-voiding a document fails at the database rather than on a flag someone forgot.
    /// </summary>
    public async Task<OperationResult> ReverseAsync(
        AppDbContext db, int entryId, DateOnly onDate, string userId, CancellationToken ct = default)
    {
        var original = await db.Set<SupplierLedgerEntry>().AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == entryId, ct);

        if (original is null)
        {
            return OperationResult.Fail("NotFound", "That ledger entry no longer exists.");
        }

        var already = await db.Set<SupplierLedgerEntry>().AsNoTracking()
            .AnyAsync(e => e.ReversesEntryId == entryId, ct);

        if (already) return OperationResult.Success;   // idempotent: already undone

        var (result, _) = await WriteAsync(db, new LedgerEntry(
            original.SupplierId, onDate, original.EntryType, -original.AmountPaisa)
        {
            PurchaseId = original.PurchaseId,
            PurchaseReturnId = original.PurchaseReturnId,
            SupplierPaymentId = original.SupplierPaymentId,
            ReversesEntryId = original.Id,
            Notes = $"Reverses #{original.Id}"
        }, userId, ct);

        return result;
    }

    /// <summary>Reverses whichever entry a document wrote. The usual call from a void.</summary>
    public async Task<OperationResult> ReverseForPurchaseAsync(
        AppDbContext db, int purchaseId, DateOnly onDate, string userId, CancellationToken ct = default) =>
        await ReverseForAsync(db, e => e.PurchaseId == purchaseId, onDate, userId, ct);

    public async Task<OperationResult> ReverseForReturnAsync(
        AppDbContext db, int returnId, DateOnly onDate, string userId, CancellationToken ct = default) =>
        await ReverseForAsync(db, e => e.PurchaseReturnId == returnId, onDate, userId, ct);

    public async Task<OperationResult> ReverseForPaymentAsync(
        AppDbContext db, int paymentId, DateOnly onDate, string userId, CancellationToken ct = default) =>
        await ReverseForAsync(db, e => e.SupplierPaymentId == paymentId, onDate, userId, ct);

    // ---- standalone entries ----

    /// <summary>
    /// What the restaurant owed a supplier on the day it started using the system.
    ///
    /// A ledger row rather than a column on <c>supplier</c>, so the balance has exactly one
    /// source. Editable only while it is that supplier's sole entry — after the first purchase
    /// or payment it is history like any other row, and a correction is an adjustment with a
    /// reason attached.
    ///
    /// Positive means the restaurant owes them; negative means the restaurant is in advance.
    /// </summary>
    public async Task<OperationResult> SetOpeningBalanceAsync(
        int supplierId,
        DateOnly onDate,
        int amountPaisa,
        string? notes = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var entries = await db.Set<SupplierLedgerEntry>()
            .Where(e => e.SupplierId == supplierId)
            .ToListAsync(ct);

        var opening = entries.FirstOrDefault(e => e.EntryType == SupplierLedgerEntryType.Opening);

        if (entries.Count > (opening is null ? 0 : 1))
        {
            return OperationResult.Fail(
                "LedgerInUse",
                "This supplier already has bills or payments. Record an adjustment instead.");
        }

        // Zero is a legitimate answer to "what did you owe them" — it just means no row.
        if (amountPaisa == 0)
        {
            if (opening is not null) db.Set<SupplierLedgerEntry>().Remove(opening);

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return OperationResult.Success;
        }

        if (opening is not null)
        {
            opening.EntryDate = onDate;
            opening.AmountPaisa = amountPaisa;
            opening.Notes = Clean(notes);

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return OperationResult.Success;
        }

        var (result, _) = await WriteAsync(db, new LedgerEntry(
            supplierId, onDate, SupplierLedgerEntryType.Opening, amountPaisa)
        {
            Notes = Clean(notes) ?? "Opening balance"
        }, userId, ct);

        if (!result.Succeeded) return result;

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }

    /// <summary>
    /// A correction with no document behind it — the case every khata has, where the supplier's
    /// book and yours differ by three hundred rupees and nobody can find why.
    ///
    /// Reason required. On the statement these render in their own style so nobody mistakes one
    /// for a bill or a payment.
    /// </summary>
    public async Task<OperationResult> AdjustAsync(
        int supplierId,
        DateOnly onDate,
        int amountPaisa,
        string reason,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        if (amountPaisa == 0)
        {
            return OperationResult.Fail("ZeroAmount", "Enter an amount.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            return OperationResult.Fail("ReasonRequired", "Say why this adjustment is being made.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var exists = await db.Set<Supplier>().AsNoTracking().AnyAsync(s => s.Id == supplierId, ct);
        if (!exists) return SupplierNotFound;

        var (result, _) = await WriteAsync(db, new LedgerEntry(
            supplierId, onDate, SupplierLedgerEntryType.Adjustment, amountPaisa)
        {
            Notes = reason.Trim()
        }, userId, ct);

        return result;
    }

    // ---- reading ----

    /// <summary>
    /// The balance, defined once. Positive means the restaurant owes the supplier.
    ///
    /// No filter, ever. Every caller — the suppliers list, the statement header, the payables
    /// report, the payment form — goes through here, so there is one definition rather than four
    /// that can drift apart.
    /// </summary>
    public static async Task<int> BalanceAsync(
        AppDbContext db, int supplierId, CancellationToken ct = default) =>
        await db.Set<SupplierLedgerEntry>().AsNoTracking()
            .Where(e => e.SupplierId == supplierId)
            .SumAsync(e => e.AmountPaisa, ct);

    /// <summary>Balances for every supplier at once, for the list screen. Same definition.</summary>
    public static async Task<Dictionary<int, int>> BalancesAsync(
        AppDbContext db, CancellationToken ct = default) =>
        await db.Set<SupplierLedgerEntry>().AsNoTracking()
            .GroupBy(e => e.SupplierId)
            .Select(g => new { SupplierId = g.Key, Balance = g.Sum(e => e.AmountPaisa) })
            .ToDictionaryAsync(x => x.SupplierId, x => x.Balance, ct);

    // ---- helpers ----

    private async Task<OperationResult> ReverseForAsync(
        AppDbContext db,
        System.Linq.Expressions.Expression<Func<SupplierLedgerEntry, bool>> match,
        DateOnly onDate,
        string userId,
        CancellationToken ct)
    {
        // The original is the one that is not itself a reversal. A document writes exactly one
        // entry, so there is never more than one candidate.
        var original = await db.Set<SupplierLedgerEntry>().AsNoTracking()
            .Where(match)
            .Where(e => e.ReversesEntryId == null)
            .Select(e => (int?)e.Id)
            .FirstOrDefaultAsync(ct);

        return original is null
            ? OperationResult.Success   // nothing was written, so nothing needs undoing
            : await ReverseAsync(db, original.Value, onDate, userId, ct);
    }

    /// <summary>
    /// The combinations <c>ck_ledger_document_shape</c> and <c>ck_ledger_sign</c> care about,
    /// refused in C# so a caller with a bug gets a sentence rather than a constraint violation.
    /// Both rules have a twin in the database; this is the friendly half, not the enforcing one.
    /// </summary>
    private static OperationResult? ValidateShape(LedgerEntry entry)
    {
        if (entry.AmountPaisa == 0)
        {
            return OperationResult.Fail("ZeroAmount", "A ledger entry can't be for nothing.");
        }

        var links = (entry.PurchaseId is not null ? 1 : 0)
                  + (entry.PurchaseReturnId is not null ? 1 : 0)
                  + (entry.SupplierPaymentId is not null ? 1 : 0);

        var expected = entry.EntryType switch
        {
            SupplierLedgerEntryType.Purchase => entry.PurchaseId is not null && links == 1,
            SupplierLedgerEntryType.PurchaseReturn => entry.PurchaseReturnId is not null && links == 1,
            SupplierLedgerEntryType.Payment => entry.SupplierPaymentId is not null && links == 1,
            _ => links == 0
        };

        if (!expected)
        {
            return OperationResult.Fail(
                "BadLedgerShape", "That entry doesn't point at the right document.");
        }

        // A reversal is the opposite of whatever it undoes, so the sign rule does not apply.
        if (entry.ReversesEntryId is not null) return null;

        return entry.EntryType switch
        {
            SupplierLedgerEntryType.Purchase when entry.AmountPaisa < 0 =>
                OperationResult.Fail("WrongSign", "A purchase increases what you owe."),
            SupplierLedgerEntryType.PurchaseReturn when entry.AmountPaisa > 0 =>
                OperationResult.Fail("WrongSign", "A return reduces what you owe."),
            _ => null
        };
    }

    private static OperationResult OwnerOnly =>
        OperationResult.Fail("Forbidden", "Only the owner can change supplier accounts.");

    private static OperationResult SupplierNotFound =>
        OperationResult.Fail("SupplierNotFound", "That supplier no longer exists. Refresh the page.");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
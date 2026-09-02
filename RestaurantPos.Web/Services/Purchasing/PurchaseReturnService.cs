using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Inventory;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>
/// One line going back.
///
/// <see cref="QuantityBase"/> rather than a purchase-unit figure, deliberately: the form shows
/// the remaining quantity in base units and passes it straight back for a "return all", so
/// returning everything can never be refused by a rounding error of one gram.
/// </summary>
public sealed record PurchaseReturnLineDraft(int PurchaseLineId, decimal QuantityBase);

/// <summary>Goods being sent back, always against one bill.</summary>
public sealed record PurchaseReturnDraft(
    int PurchaseId,
    DateOnly ReturnDate,
    IReadOnlyList<PurchaseReturnLineDraft> Lines)
{
    public string? Reason { get; init; }
    public string? Notes { get; init; }
}

/// <summary>
/// Goods going back to a supplier.
///
/// Always against a specific bill, which is what turns "you cannot return more than you bought"
/// into a countable rule rather than a judgement call. The rate is never re-entered either — a
/// return is valued at the rate on the original line, because that is what the supplier will
/// credit, and letting someone type a different one would let a return quietly become a
/// renegotiation.
///
/// Stock comes out of the bill's receiving location, never a chosen one. If the item has since
/// been transferred to the kitchen, it gets transferred back first — otherwise a return could
/// take a store room negative through the back door.
///
/// If the supplier hands cash back, that is a separate <c>SupplierPayment</c> with
/// <c>Direction = Received</c>. Two events, two rows, both visible on the statement, rather than
/// one clever row that has to be explained every time someone reads it.
/// </summary>
public sealed class PurchaseReturnService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    StockService stock,
    SupplierLedgerService ledger,
    ILogger<PurchaseReturnService> logger)
{
    // ---- recording ----

    public async Task<(OperationResult Result, int ReturnId)> CreateAsync(
        PurchaseReturnDraft draft, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return (OwnerOnly, 0);

        if (draft.Lines.Count == 0)
        {
            return (OperationResult.Fail("EmptyReturn", "Pick at least one item to send back."), 0);
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var purchase = await db.Set<Purchase>()
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Id == draft.PurchaseId, ct);

        if (purchase is null) return (PurchaseNotFound, 0);

        if (purchase.IsVoided)
        {
            return (OperationResult.Fail(
                "PurchaseVoided", "That bill has been voided. There's nothing to send back."), 0);
        }

        if (draft.ReturnDate < purchase.PurchaseDate)
        {
            return (OperationResult.Fail(
                "BadReturnDate", "The return can't be dated before the bill it's against."), 0);
        }

        var alreadyReturned = await PurchaseBalances.ReturnedQuantityByLineAsync(db, purchase.Id, ct);

        var itemIds = purchase.Lines.Select(l => l.InventoryItemId).Distinct().ToList();

        var items = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => itemIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, ct);

        var validated = ValidateLines(draft, purchase, alreadyReturned, items);
        if (validated is not null) return (validated, 0);

        var now = DateTime.UtcNow;

        var purchaseReturn = new PurchaseReturn
        {
            ReturnNo = await DocumentNumbers.NextReturnNoAsync(db, ct),
            PurchaseId = purchase.Id,
            ReturnDate = draft.ReturnDate,
            Reason = Clean(draft.Reason),
            Notes = Clean(draft.Notes),
            CreatedByUserId = userId,
            CreatedAtUtc = now
        };

        foreach (var line in draft.Lines)
        {
            var source = purchase.Lines.First(l => l.Id == line.PurchaseLineId);

            purchaseReturn.Lines.Add(new PurchaseReturnLine
            {
                PurchaseLineId = source.Id,
                QuantityBase = line.QuantityBase,

                // The original rate, never a new one. Rounded half-up, the same way every other
                // paisa figure in this module is.
                LineTotalPaisa = (int)decimal.Round(
                    line.QuantityBase * source.UnitCostPerBasePaisa, 0, MidpointRounding.AwayFromZero)
            });
        }

        purchaseReturn.TotalPaisa = purchaseReturn.Lines.Sum(l => l.LineTotalPaisa);

        db.Set<PurchaseReturn>().Add(purchaseReturn);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Failed to save return against purchase {PurchaseId}", purchase.Id);
            return (OperationResult.Fail("SaveFailed", "Couldn't record that return. Try again."), 0);
        }

        // Batches created by this bill, so a tracked item goes back out of the lot it came in on.
        var lineIds = purchase.Lines.Select(l => l.Id).ToList();

        var batchByLine = await db.Set<StockBatch>().AsNoTracking()
            .Where(b => b.PurchaseLineId != null && lineIds.Contains(b.PurchaseLineId.Value))
            .ToDictionaryAsync(b => b.PurchaseLineId!.Value, b => b.Id, ct);

        foreach (var line in purchaseReturn.Lines)
        {
            var source = purchase.Lines.First(l => l.Id == line.PurchaseLineId);
            var item = items[source.InventoryItemId];

            int? batchId = item.TracksExpiry
                ? batchByLine.GetValueOrDefault(source.Id)
                : null;

            if (item.TracksExpiry && batchId is null)
            {
                // Only reachable if expiry tracking was switched on after this bill was entered,
                // so the delivery never created a lot. The stock is still there to send back;
                // it just is not attributable to a batch.
                logger.LogInformation(
                    "Return {ReturnNo}: no batch for {Item} — the bill predates expiry tracking",
                    purchaseReturn.ReturnNo, item.Name);
            }

            var (moved, _) = await stock.ApplyAsync(db, new StockChange(
                source.InventoryItemId,
                purchase.StorageLocationId,
                MovementType.PurchaseReturn,
                -line.QuantityBase)
            {
                EnteredUnitSnapshot = source.EnteredUnitSnapshot,
                UnitsPerPurchaseSnapshot = source.UnitsPerPurchaseSnapshot,

                // Non-negative on the row; StockService signs it from the quantity so the
                // weighted average loses exactly the value that came in with this stock.
                TotalCostPaisa = line.LineTotalPaisa,
                StockBatchId = batchId,
                PurchaseReturnLineId = line.Id,
                Notes = purchaseReturn.ReturnNo
            }, userId, ct);

            if (!moved.Succeeded)
            {
                // StockService refuses to take a store room negative, which is the real gate
                // here: the goods are not where the bill left them.
                return (OperationResult.Fail(
                    "StockMoved",
                    $"{item.Name} isn't in {await LocationNameAsync(db, purchase.StorageLocationId, ct)} " +
                    "any more. Transfer it back there first."), 0);
            }
        }

        var (written, _) = await ledger.WriteAsync(db, new LedgerEntry(
            purchase.SupplierId,
            draft.ReturnDate,
            SupplierLedgerEntryType.PurchaseReturn,
            -purchaseReturn.TotalPaisa)
        {
            PurchaseReturnId = purchaseReturn.Id,
            Notes = $"{purchaseReturn.ReturnNo} against {purchase.PurchaseNo}"
        }, userId, ct);

        if (!written.Succeeded) return (written, 0);

        await tx.CommitAsync(ct);
        return (OperationResult.Success, purchaseReturn.Id);
    }

    // ---- voiding ----

    /// <summary>
    /// Undoes a return: the stock comes back in, and the debt goes back on.
    ///
    /// No gate worth having. Putting stock back is an increase, which no location rule can
    /// refuse, and the supplier is owed again for goods that turned out not to have gone back.
    /// </summary>
    public async Task<OperationResult> VoidAsync(
        int returnId, string? reason = null, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var purchaseReturn = await db.Set<PurchaseReturn>()
            .Include(r => r.Lines)
            .FirstOrDefaultAsync(r => r.Id == returnId, ct);

        if (purchaseReturn is null) return NotFound;
        if (purchaseReturn.IsVoided) return OperationResult.Success;

        var lineIds = purchaseReturn.Lines.Select(l => l.Id).ToList();

        var movementIds = await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.PurchaseReturnLineId != null
                        && lineIds.Contains(m.PurchaseReturnLineId.Value)
                        && m.ReversesMovementId == null)
            .Select(m => m.Id)
            .ToListAsync(ct);

        foreach (var movementId in movementIds)
        {
            var reversed = await stock.ReverseAsync(db, movementId, userId, ct);
            if (!reversed.Succeeded) return reversed;
        }

        var ledgerReversed = await ledger.ReverseForReturnAsync(
            db, returnId, DateOnly.FromDateTime(DateTime.Now), userId, ct);

        if (!ledgerReversed.Succeeded) return ledgerReversed;

        purchaseReturn.IsVoided = true;
        purchaseReturn.VoidedAtUtc = DateTime.UtcNow;
        purchaseReturn.VoidedByUserId = userId;
        purchaseReturn.VoidReason = Clean(reason);

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return OperationResult.Success;
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Failed to void return {ReturnId}", returnId);
            return OperationResult.Fail("VoidFailed", "Couldn't void that return. Try again.");
        }
    }

    // ---- reading ----

    /// <summary>
    /// What the return form shows: every line of the bill with how much of it can still go back.
    ///
    /// Base units, because that is what <see cref="PurchaseReturnLineDraft"/> takes — the form
    /// divides by the snapshot for display and sends the exact figure back untouched.
    /// </summary>
    public async Task<List<ReturnableLine>> ReturnableAsync(
        int purchaseId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var lines = await db.Set<PurchaseLine>().AsNoTracking()
            .Where(l => l.PurchaseId == purchaseId)
            .OrderBy(l => l.LineNo)
            .ToListAsync(ct);

        if (lines.Count == 0) return [];

        var returned = await PurchaseBalances.ReturnedQuantityByLineAsync(db, purchaseId, ct);

        return lines
            .Select(l => new ReturnableLine(
                l.Id,
                l.InventoryItemId,
                l.ItemNameSnapshot,
                l.EnteredUnitSnapshot,
                l.UnitsPerPurchaseSnapshot ?? 1m,
                l.QuantityBase,
                returned.GetValueOrDefault(l.Id),
                l.UnitCostPerBasePaisa))
            .ToList();
    }

    // ---- helpers ----

    private static OperationResult? ValidateLines(
        PurchaseReturnDraft draft,
        Purchase purchase,
        IReadOnlyDictionary<int, decimal> alreadyReturned,
        IReadOnlyDictionary<int, InventoryItem> items)
    {
        if (draft.Lines.Select(l => l.PurchaseLineId).Distinct().Count() != draft.Lines.Count)
        {
            return OperationResult.Fail("DuplicateLine", "That item is listed twice on the return.");
        }

        foreach (var line in draft.Lines)
        {
            var source = purchase.Lines.FirstOrDefault(l => l.Id == line.PurchaseLineId);

            if (source is null)
            {
                return OperationResult.Fail(
                    "LineNotOnBill", "One of those lines isn't on this bill. Refresh and try again.");
            }

            var name = items.TryGetValue(source.InventoryItemId, out var item)
                ? item.Name
                : source.ItemNameSnapshot;

            if (line.QuantityBase <= 0)
            {
                return OperationResult.Fail("BadQuantity", $"Enter a quantity for {name}.");
            }

            var remaining = source.QuantityBase - alreadyReturned.GetValueOrDefault(source.Id);

            if (line.QuantityBase > remaining)
            {
                return OperationResult.Fail(
                    "OverReturn",
                    remaining <= 0
                        ? $"All of the {name} on this bill has already gone back."
                        : $"Only {Quantity(remaining)} of the {name} is left to return.");
            }
        }

        return null;
    }

    private static async Task<string> LocationNameAsync(
        AppDbContext db, int locationId, CancellationToken ct) =>
        await db.Set<StorageLocation>().AsNoTracking()
            .Where(l => l.Id == locationId)
            .Select(l => l.Name)
            .FirstOrDefaultAsync(ct) ?? "that location";

    private static string Quantity(decimal value) => value.ToString("0.###");

    private static OperationResult NotFound =>
        OperationResult.Fail("NotFound", "That return no longer exists. Refresh the page.");

    private static OperationResult PurchaseNotFound =>
        OperationResult.Fail("PurchaseNotFound", "That bill no longer exists. Refresh the page.");

    private static OperationResult OwnerOnly =>
        OperationResult.Fail("Forbidden", "Only the owner can record returns.");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>One line of a bill, with how much of it can still be sent back.</summary>
public sealed record ReturnableLine(
    int PurchaseLineId,
    int InventoryItemId,
    string ItemName,
    string? PurchaseUnit,
    decimal UnitsPerPurchase,
    decimal ReceivedBase,
    decimal ReturnedBase,
    decimal UnitCostPerBasePaisa)
{
    public decimal RemainingBase => ReceivedBase - ReturnedBase;

    public bool CanReturn => RemainingBase > 0;

    /// <summary>For display: 4000 g shown as 4 kg when the item is bought by the kg.</summary>
    public decimal RemainingEntered =>
        UnitsPerPurchase == 0 ? RemainingBase : decimal.Round(RemainingBase / UnitsPerPurchase, 3);

    /// <summary>What sending all of it back would credit.</summary>
    public int RemainingValuePaisa =>
        (int)decimal.Round(RemainingBase * UnitCostPerBasePaisa, 0, MidpointRounding.AwayFromZero);
}
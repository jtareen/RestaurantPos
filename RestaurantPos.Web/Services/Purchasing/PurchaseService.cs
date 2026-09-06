using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Inventory;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>
/// One item on a bill being entered.
///
/// <see cref="QuantityEntered"/> is in whatever unit the delivery was counted in — normally the
/// item's purchase unit, but see <see cref="EnteredUnit"/>. Base units are derived on save and
/// the conversion factor is snapshotted, so editing the item later never rewrites history.
///
/// <see cref="LineTotalPaisa"/> is the money and is authoritative. The form lets the Owner type
/// a rate or a total and fills in the other; what arrives here is the total, because a rate times
/// a decimal quantity does not reliably land on a whole paisa.
/// </summary>
public sealed record PurchaseLineDraft(
    int InventoryItemId,
    decimal QuantityEntered,
    int LineTotalPaisa)
{
    /// <summary>Required when the item tracks expiry. Creates the batch.</summary>
    public DateOnly? ExpiryDate { get; init; }
    public string? BatchCode { get; init; }
    public string? Notes { get; init; }

    /// <summary>
    /// What this delivery was actually counted in, when it is not the item's usual purchase
    /// unit — "bag" against an item normally bought by the bori. Null uses the item's default.
    ///
    /// The item still owns the base unit; this only changes what the Owner counted in on the
    /// way in. Set it together with <see cref="UnitsPerPurchaseOverride"/> or not at all: a unit
    /// name without a conversion factor is not enough to work out what arrived.
    /// </summary>
    public string? EnteredUnit { get; init; }

    /// <summary>Base units in one <see cref="EnteredUnit"/>. 5000 for a 5 kg bag of flour.</summary>
    public decimal? UnitsPerPurchaseOverride { get; init; }
}

/// <summary>A bill being entered. Assembled in the UI and written in one go.</summary>
public sealed record PurchaseDraft(
    int SupplierId,
    DateOnly PurchaseDate,
    int StorageLocationId,
    IReadOnlyList<PurchaseLineDraft> Lines)
{
    /// <summary>Defaults to PurchaseDate + the supplier's credit days.</summary>
    public DateOnly? DueDate { get; init; }

    public string? SupplierInvoiceNo { get; init; }
    public int DiscountPaisa { get; init; }

    public ChargeType TaxType { get; init; } = ChargeType.None;
    public decimal? TaxRate { get; init; }
    public int TaxAmountPaisa { get; init; }
    public TaxMode? TaxMode { get; init; }

    public int OtherChargesPaisa { get; init; }
    public string? Notes { get; init; }

    /// <summary>
    /// Set by the "paid in full now" checkbox. Writes the payment and its allocation in the same
    /// transaction, which is what stops a cash purchase from being a special case the Owner has
    /// to think about.
    /// </summary>
    public PaymentMethod? PayNowMethod { get; init; }
    public string? PayNowReference { get; init; }
}

/// <summary>
/// Recording and voiding purchases.
///
/// There is no draft state. Lines are assembled in memory in the UI, exactly as <c>Cart</c>
/// assembles an order, and the whole document — bill, lines, batches, stock movements, ledger
/// entry and optionally a payment — is written in one transaction. A delivery abandoned halfway
/// through entry leaves nothing behind.
///
/// After that, the bill is frozen apart from notes, invoice number and due date. Nothing else
/// gives: the quantities are in the stock ledger and the amount is in the money ledger, and
/// letting someone edit a total after the fact would silently un-say both.
/// </summary>
public sealed class PurchaseService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    StockService stock,
    SupplierLedgerService ledger,
    SupplierPaymentService payments,
    ILogger<PurchaseService> logger)
{
    // ---- recording ----

    public async Task<(OperationResult Result, int PurchaseId)> CreateAsync(
        PurchaseDraft draft, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return (OwnerOnly, 0);

        if (draft.Lines.Count == 0)
        {
            return (OperationResult.Fail("EmptyPurchase", "Add at least one item first."), 0);
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var supplier = await db.Set<Supplier>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == draft.SupplierId, ct);

        if (supplier is null) return (SupplierNotFound, 0);

        if (!supplier.IsActive)
        {
            return (OperationResult.Fail(
                "SupplierInactive", $"{supplier.Name} is hidden. Restore them first."), 0);
        }

        var location = await db.Set<StorageLocation>().AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == draft.StorageLocationId, ct);

        if (location is null || !location.IsActive)
        {
            return (OperationResult.Fail(
                "LocationInactive", "That storage location isn't available."), 0);
        }

        var itemIds = draft.Lines.Select(l => l.InventoryItemId).Distinct().ToList();

        var items = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => itemIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, ct);

        var validated = ValidateLines(draft, items);
        if (validated is not null) return (validated, 0);

        var dueDate = draft.DueDate
            ?? (supplier.CreditDays is int days ? draft.PurchaseDate.AddDays(days) : null);

        var now = DateTime.UtcNow;

        var purchase = new Purchase
        {
            PurchaseNo = await DocumentNumbers.NextPurchaseNoAsync(db, ct),
            SupplierId = draft.SupplierId,
            PurchaseDate = draft.PurchaseDate,
            DueDate = dueDate,
            SupplierInvoiceNo = Clean(draft.SupplierInvoiceNo),
            StorageLocationId = draft.StorageLocationId,
            DiscountPaisa = draft.DiscountPaisa,
            TaxType = draft.TaxType,
            TaxRate = draft.TaxRate,
            TaxMode = draft.TaxMode,
            TaxPaisa = draft.TaxAmountPaisa,
            OtherChargesPaisa = draft.OtherChargesPaisa,
            Notes = Clean(draft.Notes),
            CreatedByUserId = userId,
            CreatedAtUtc = now
        };

        var lineNo = 1;

        foreach (var line in draft.Lines)
        {
            var item = items[line.InventoryItemId];

            // The item's default unless this delivery says otherwise. Flour is normally bought
            // by the bori; when it arrives in 5 kg bags the line carries "bag" and its own
            // factor, converts once here, and snapshots both — so the bill still reads in bags
            // long after the item's default has changed to something else.
            var enteredUnit = string.IsNullOrWhiteSpace(line.EnteredUnit)
                ? item.PurchaseUnit
                : line.EnteredUnit.Trim();

            var unitsPerPurchase = line.UnitsPerPurchaseOverride ?? item.UnitsPerPurchase;

            var quantityBase = decimal.Round(line.QuantityEntered * unitsPerPurchase, 3);

            purchase.Lines.Add(new PurchaseLine
            {
                LineNo = lineNo++,
                InventoryItemId = item.Id,
                ItemNameSnapshot = item.Name,
                QuantityBase = quantityBase,
                QuantityEntered = line.QuantityEntered,
                EnteredUnitSnapshot = enteredUnit,
                UnitsPerPurchaseSnapshot = unitsPerPurchase,
                LineTotalPaisa = line.LineTotalPaisa,
                UnitCostPerBasePaisa = PurchaseTotals.UnitCostPerBase(line.LineTotalPaisa, quantityBase),
                ExpiryDate = line.ExpiryDate,
                BatchCode = Clean(line.BatchCode),
                Notes = Clean(line.Notes)
            });
        }

        PurchaseTotals.Apply(purchase, PurchaseTotals.Subtotal(purchase.Lines));

        db.Set<Purchase>().Add(purchase);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Failed to save purchase for supplier {SupplierId}", draft.SupplierId);
            return (OperationResult.Fail("SaveFailed", "Couldn't record that purchase. Try again."), 0);
        }

        // Stock, line by line. The lines have ids now, which the movements and batches need.
        foreach (var line in purchase.Lines.OrderBy(l => l.LineNo))
        {
            var item = items[line.InventoryItemId];
            int? batchId = null;

            if (item.TracksExpiry)
            {
                var batch = new StockBatch
                {
                    InventoryItemId = item.Id,
                    PurchaseLineId = line.Id,
                    BatchCode = line.BatchCode,
                    ExpiryDate = line.ExpiryDate,
                    ReceivedOn = draft.PurchaseDate,
                    CreatedAtUtc = now
                };

                db.Set<StockBatch>().Add(batch);
                await db.SaveChangesAsync(ct);

                batchId = batch.Id;
            }

            var (moved, _) = await stock.ApplyAsync(db, new StockChange(
                line.InventoryItemId,
                purchase.StorageLocationId,
                MovementType.Purchase,
                line.QuantityBase)
            {
                QuantityEntered = line.QuantityEntered,
                EnteredUnitSnapshot = line.EnteredUnitSnapshot,
                UnitsPerPurchaseSnapshot = line.UnitsPerPurchaseSnapshot,

                // The line total as entered. Under inclusive tax that figure contains the tax,
                // which is the honest cost for a restaurant that cannot reclaim it — see the
                // note on tax mode in the lifecycle rules.
                TotalCostPaisa = line.LineTotalPaisa,
                StockBatchId = batchId,
                PurchaseLineId = line.Id,
                Notes = purchase.PurchaseNo
            }, userId, ct);

            if (!moved.Succeeded) return (moved, 0);
        }

        var (written, _) = await ledger.WriteAsync(db, new LedgerEntry(
            purchase.SupplierId,
            purchase.PurchaseDate,
            SupplierLedgerEntryType.Purchase,
            purchase.TotalPaisa)
        {
            PurchaseId = purchase.Id,
            Notes = purchase.PurchaseNo
        }, userId, ct);

        if (!written.Succeeded) return (written, 0);

        // Settle from any unapplied payment before anything else. Skipped when the Owner is
        // paying outright — he is handing over cash for the whole bill, and mixing the two
        // would leave a payment half-spent for no reason he asked for.
        if (draft.PayNowMethod is null && purchase.TotalPaisa > 0)
        {
            var applied = await SupplierPaymentService.ApplyAvailableCreditAsync(db, purchase.Id, ct);

            if (applied > 0)
            {
                logger.LogInformation(
                    "{PurchaseNo}: settled {Applied} from money already paid to supplier {SupplierId}",
                    purchase.PurchaseNo, applied, purchase.SupplierId);
            }
        }

        if (draft.PayNowMethod is PaymentMethod method && purchase.TotalPaisa > 0)
        {
            var (paid, _) = await payments.RecordAsync(db, new PaymentDraft(
                purchase.SupplierId,
                purchase.PurchaseDate,
                PaymentDirection.Paid,
                purchase.TotalPaisa,
                method)
            {
                Reference = draft.PayNowReference,
                Notes = $"Paid with {purchase.PurchaseNo}",
                Allocations = [new AllocationDraft(purchase.Id, purchase.TotalPaisa)]
            }, userId, ct);

            if (!paid.Succeeded) return (paid, 0);
        }

        await tx.CommitAsync(ct);
        return (OperationResult.Success, purchase.Id);
    }

    // ---- voiding ----

    /// <summary>
    /// Undoes a bill completely: the stock goes back out, the debt comes off, and any payment
    /// applied to it becomes on-account credit.
    ///
    /// Refused when the goods have moved on, because a void has to be able to put the world back
    /// exactly. When it is refused there is always a correct alternative, and the message says
    /// which one — a purchase return for what is going back to the supplier, a wastage or count
    /// entry for the rest.
    ///
    /// Deliberately not checked: how old the bill is, or whether it has been paid. Age is no
    /// reason to block a correction, and a paid bill that was wrong is exactly the case the
    /// on-account rule exists for.
    /// </summary>
    public async Task<OperationResult> VoidAsync(
        int purchaseId, string? reason = null, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var purchase = await db.Set<Purchase>()
            .Include(p => p.Lines)
            .FirstOrDefaultAsync(p => p.Id == purchaseId, ct);

        if (purchase is null) return NotFound;
        if (purchase.IsVoided) return OperationResult.Success;

        var returned = await db.Set<PurchaseReturn>().AsNoTracking()
            .Where(r => r.PurchaseId == purchaseId && !r.IsVoided)
            .Select(r => r.ReturnNo)
            .ToListAsync(ct);

        if (returned.Count > 0)
        {
            return OperationResult.Fail(
                "HasReturn",
                $"There's a return against this bill ({string.Join(", ", returned)}). Void that first.");
        }

        var blocked = await FindConsumedAsync(db, purchase, ct);
        if (blocked is not null) return blocked;

        // Reverse every movement this bill wrote. ReverseAsync is idempotent, so a retry after a
        // partial failure cannot double-reverse.
        var lineIds = purchase.Lines.Select(l => l.Id).ToList();

        var movementIds = await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.PurchaseLineId != null
                        && lineIds.Contains(m.PurchaseLineId.Value)
                        && m.ReversesMovementId == null)
            .Select(m => m.Id)
            .ToListAsync(ct);

        foreach (var movementId in movementIds)
        {
            var reversed = await stock.ReverseAsync(db, movementId, userId, ct);
            if (!reversed.Succeeded) return reversed;
        }

        var today = DateOnly.FromDateTime(DateTime.Now);

        var ledgerReversed = await ledger.ReverseForPurchaseAsync(db, purchaseId, today, userId, ct);
        if (!ledgerReversed.Succeeded) return ledgerReversed;

        // The payments stay; only their link to this bill goes. Real money that changed hands
        // does not become wrong because the bill was.
        var released = await SupplierPaymentService.ReleaseAllocationsForPurchaseAsync(db, purchaseId, ct);

        if (released > 0)
        {
            logger.LogInformation(
                "Voiding {PurchaseNo} released {Count} allocation(s) to on-account credit",
                purchase.PurchaseNo, released);
        }

        purchase.IsVoided = true;
        purchase.VoidedAtUtc = DateTime.UtcNow;
        purchase.VoidedByUserId = userId;
        purchase.VoidReason = Clean(reason);

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return OperationResult.Success;
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Failed to void purchase {PurchaseId}", purchaseId);
            return OperationResult.Fail("VoidFailed", "Couldn't void that bill. Try again.");
        }
    }

    // ---- editing ----

    /// <summary>
    /// The three fields a posted bill will give up. None of them touches stock or the amount
    /// owed, which is exactly why they are the three.
    /// </summary>
    public async Task<OperationResult> UpdateDetailsAsync(
        int purchaseId,
        string? supplierInvoiceNo,
        DateOnly? dueDate,
        string? notes,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var purchase = await db.Set<Purchase>().FirstOrDefaultAsync(p => p.Id == purchaseId, ct);
        if (purchase is null) return NotFound;

        if (dueDate is not null && dueDate < purchase.PurchaseDate)
        {
            return OperationResult.Fail("BadDueDate", "The due date can't be before the bill date.");
        }

        purchase.SupplierInvoiceNo = Clean(supplierInvoiceNo);
        purchase.DueDate = dueDate;
        purchase.Notes = Clean(notes);
        purchase.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return OperationResult.Success;
    }

    // ---- helpers ----

    /// <summary>
    /// The void gate: is everything this bill brought in still sitting where it landed?
    ///
    /// Checked before anything is written so the refusal can name the item and the shortfall.
    /// <c>StockService</c> would refuse the reversal anyway — a negative at a store room is
    /// impossible — but "3 kg of Chicken has already been used" is an instruction, and
    /// "insufficient stock" halfway through a loop is not.
    ///
    /// Aggregated by item, because one bill may carry the same item on two lines and the
    /// reversals compound.
    /// </summary>
    private static async Task<OperationResult?> FindConsumedAsync(
        AppDbContext db, Purchase purchase, CancellationToken ct)
    {
        var required = purchase.Lines
            .GroupBy(l => l.InventoryItemId)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.QuantityBase));

        var itemIds = required.Keys.ToList();

        var onHand = await db.Set<InventoryStock>().AsNoTracking()
            .Where(s => s.StorageLocationId == purchase.StorageLocationId
                        && itemIds.Contains(s.InventoryItemId))
            .ToDictionaryAsync(s => s.InventoryItemId, s => s.QuantityBase, ct);

        var names = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => itemIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, i => i.Name, ct);

        foreach (var (itemId, needed) in required)
        {
            var have = onHand.GetValueOrDefault(itemId, 0m);
            if (have >= needed) continue;

            var used = needed - have;
            var name = names.GetValueOrDefault(itemId, "that item");

            return OperationResult.Fail(
                "StockConsumed",
                $"{Quantity(used)} of the {Quantity(needed)} of {name} has already been used. " +
                "Record a purchase return for what's going back instead.");
        }

        // Tracked items go further: the batch this bill created must still hold everything it
        // received. A same-quantity balance made up of a later delivery is not the same stock.
        var batches = await db.Set<StockBatch>().AsNoTracking()
            .Where(b => b.PurchaseLineId != null
                        && purchase.Lines.Select(l => l.Id).Contains(b.PurchaseLineId.Value))
            .Select(b => new { b.Id, b.PurchaseLineId, b.InventoryItemId })
            .ToListAsync(ct);

        foreach (var batch in batches)
        {
            var remaining = await db.Set<StockMovement>().AsNoTracking()
                .Where(m => m.StockBatchId == batch.Id)
                .SumAsync(m => m.QuantityBase, ct);

            var received = purchase.Lines.First(l => l.Id == batch.PurchaseLineId).QuantityBase;

            if (remaining >= received) continue;

            var name = names.GetValueOrDefault(batch.InventoryItemId, "that item");

            return OperationResult.Fail(
                "BatchConsumed",
                $"Some of the {name} from this bill has already been used or moved. " +
                "Record a purchase return for what's going back instead.");
        }

        return null;
    }

    private static OperationResult? ValidateLines(
        PurchaseDraft draft, IReadOnlyDictionary<int, InventoryItem> items)
    {
        foreach (var line in draft.Lines)
        {
            if (!items.TryGetValue(line.InventoryItemId, out var item))
            {
                return OperationResult.Fail(
                    "ItemGone", "Something on this bill is no longer in your item list. Refresh and try again.");
            }

            if (!item.IsActive)
            {
                return OperationResult.Fail("ItemInactive", $"{item.Name} is hidden. Restore it first.");
            }

            if (line.QuantityEntered <= 0)
            {
                return OperationResult.Fail("BadQuantity", $"Enter a quantity for {item.Name}.");
            }

            // A unit override is two facts or none. A name without a factor cannot be converted,
            // and a factor of zero would make the whole delivery weigh nothing.
            if (line.UnitsPerPurchaseOverride is <= 0)
            {
                return OperationResult.Fail(
                    "BadFactor",
                    $"How many {item.BaseUnit} are in one {line.EnteredUnit ?? item.PurchaseUnit}?");
            }

            if (!string.IsNullOrWhiteSpace(line.EnteredUnit) && line.UnitsPerPurchaseOverride is null)
            {
                return OperationResult.Fail(
                    "BadFactor",
                    $"You've entered {item.Name} in {line.EnteredUnit.Trim()}. " +
                    $"How many {item.BaseUnit} are in one?");
            }

            if (line.LineTotalPaisa < 0)
            {
                return OperationResult.Fail("BadAmount", $"Enter a valid amount for {item.Name}.");
            }

            if (item.TracksExpiry && line.ExpiryDate is null)
            {
                return OperationResult.Fail("ExpiryRequired", $"{item.Name} needs an expiry date.");
            }
        }

        if (draft.DiscountPaisa < 0 || draft.OtherChargesPaisa < 0 || draft.TaxAmountPaisa < 0)
        {
            return OperationResult.Fail("BadAmount", "Amounts can't be negative.");
        }

        if (draft.TaxType == ChargeType.Percent && draft.TaxRate is not (>= 0 and <= 100))
        {
            return OperationResult.Fail("BadTaxRate", "Enter a tax rate between 0 and 100.");
        }

        if (draft.DueDate is not null && draft.DueDate < draft.PurchaseDate)
        {
            return OperationResult.Fail("BadDueDate", "The due date can't be before the bill date.");
        }

        var subtotal = draft.Lines.Sum(l => l.LineTotalPaisa);

        return draft.DiscountPaisa > subtotal
            ? OperationResult.Fail("DiscountTooBig", "The discount is more than the bill.")
            : null;
    }

    private static string Quantity(decimal value) => value.ToString("0.###");

    private static OperationResult NotFound =>
        OperationResult.Fail("NotFound", "That bill no longer exists. Refresh the page.");

    private static OperationResult SupplierNotFound =>
        OperationResult.Fail("SupplierNotFound", "That supplier no longer exists. Refresh the page.");

    private static OperationResult OwnerOnly =>
        OperationResult.Fail("Forbidden", "Only the owner can record purchases.");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
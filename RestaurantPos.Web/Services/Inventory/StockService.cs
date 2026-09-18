using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Inventory;

/// <summary>
/// One movement to write. Signed: positive in, negative out, never zero.
///
/// Deliberately a record rather than a long parameter list — a movement carries eleven optional
/// links and the check constraints care which combination is present, so naming them at the call
/// site is the difference between a readable caller and a row of nulls.
/// </summary>
public sealed record StockChange(
    int InventoryItemId,
    int StorageLocationId,
    MovementType MovementType,
    decimal QuantityBase)
{
    /// <summary>What the user actually typed, e.g. 2 (bori).</summary>
    public decimal? QuantityEntered { get; init; }
    public string? EnteredUnitSnapshot { get; init; }
    public decimal? UnitsPerPurchaseSnapshot { get; init; }

    /// <summary>Required on opening, purchase and purchase return. Null on everything else.</summary>
    public int? TotalCostPaisa { get; init; }

    public int? StockBatchId { get; init; }
    public int? StockTransferId { get; init; }
    public int? OrderItemId { get; init; }
    public int? PurchaseLineId { get; init; }
    public int? PurchaseReturnLineId { get; init; }

    /// <summary>Required on wastage, optional on adjustment, null everywhere else.</summary>
    public StockReason? Reason { get; init; }

    /// <summary>Set only by <see cref="StockService.ReverseAsync"/>.</summary>
    public int? ReversesMovementId { get; init; }

    public string? Notes { get; init; }
}

/// <summary>
/// The only class that writes <c>stock_movement</c> and <c>inventory_stock</c>.
///
/// That single rule is what keeps the ledger honest. Every quantity that moves anywhere — a
/// delivery, a transfer, a wasted tray of chicken, a KOT deduction, the reversal of a voided
/// bill — goes through <see cref="ApplyAsync"/>, which takes the row lock, refuses what must be
/// refused, stamps the running balance and moves the average cost. Nothing else in the codebase
/// touches those two tables, so there is exactly one place where the invariants can be wrong.
///
/// Two shapes of method here:
///
///   * <b>Composable</b> — <see cref="ApplyAsync"/>, <see cref="ApplyFefoAsync"/>,
///     <see cref="ReverseAsync"/> take a caller's <see cref="AppDbContext"/> and run inside the
///     caller's transaction. PurchaseService writes its bill and its stock in one commit this way.
///   * <b>Standalone</b> — <see cref="TransferAsync"/>, <see cref="WasteAsync"/>,
///     <see cref="AdjustAsync"/>, <see cref="OpeningAsync"/> own their context and transaction,
///     because a transfer is a whole user action by itself.
/// </summary>
public sealed class StockService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    InventoryNotifier notifier,
    ILogger<StockService> logger)
{
    // ---- the core primitive ----

    /// <summary>
    /// Writes one movement and moves one balance, inside the caller's transaction.
    ///
    /// Takes <c>FOR UPDATE</c> on the stock row before reading it. Without that lock two
    /// concurrent writers both read the same balance and both stamp the same
    /// <c>balance_after_base</c>, which leaves a ledger that no longer adds up to its own cache —
    /// and nothing downstream would ever notice.
    ///
    /// Saves before returning, so a second change to the same row in the same transaction sees
    /// the first one's balance.
    /// </summary>
    public async Task<(OperationResult Result, StockMovement? Movement)> ApplyAsync(
        AppDbContext db, StockChange change, string userId, CancellationToken ct = default)
    {
        if (change.QuantityBase == 0)
        {
            return (OperationResult.Fail("ZeroQuantity", "Enter a quantity."), null);
        }

        var shape = ValidateShape(change);
        if (shape is not null) return (shape, null);

        // FOR UPDATE, so the read and the write are one step as far as any other writer is
        // concerned. FromSql returns the tracked entity, so the update below is ordinary EF.
        var stock = await db.Set<InventoryStock>()
            .FromSql($"""
                SELECT * FROM inventory_stock
                WHERE inventory_item_id = {change.InventoryItemId}
                  AND storage_location_id = {change.StorageLocationId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

        if (stock is null)
        {
            // Every (item, location) pair is meant to have a row from the moment either is
            // created. Reaching here means EnsureRows was skipped somewhere.
            logger.LogError(
                "No stock row for item {ItemId} at location {LocationId}",
                change.InventoryItemId, change.StorageLocationId);

            return (OperationResult.Fail(
                "NoStockRow", "That item isn't set up for this location. Refresh and try again."), null);
        }

        var previousBalance = stock.QuantityBase;
        var newBalance = previousBalance + change.QuantityBase;

        if (newBalance < 0)
        {
            // A sale is the one thing that is never blocked: the food has left the kitchen
            // whatever the system thinks, and a negative self-corrects when stock arrives.
            // Everything else — transfers, wastage, returns, a void putting stock back out —
            // happens with the item in someone's hand, so there is always time to count first.
            if (change.MovementType != MovementType.Sale)
            {
                return (OperationResult.Fail(
                    "InsufficientStock",
                    $"Only {Quantity(stock.QuantityBase)} left there. Count it or move stock in first."), null);
            }

            if (!stock.AllowsNegative)
            {
                // ck_stock_non_negative would refuse this anyway; catching it here gives a
                // sentence instead of a constraint violation.
                return (OperationResult.Fail(
                    "NotAServicePoint", "Sales can only come out of a service point."), null);
            }
        }

        // Only the three costed types move the weighted average. A sale is priced against that
        // average and must never feed back into it, so it does not need the total either — which
        // matters, because this runs once per ingredient on every kitchen ticket.
        var movesAverage = change.MovementType is MovementType.Opening
            or MovementType.Purchase or MovementType.PurchaseReturn;

        // Read before mutating: the weighted average is computed against the total on hand as
        // it stood before this movement.
        var totalBefore = !movesAverage || change.TotalCostPaisa is null
            ? 0m
            : await db.Set<InventoryStock>()
                .Where(s => s.InventoryItemId == change.InventoryItemId)
                .SumAsync(s => s.QuantityBase, ct);

        // What this food cost, stamped here rather than by the caller so every sale path picks it
        // up — the kitchen deduction, the re-deduction after a partial void, and each batch a
        // FEFO split writes. A reversal already carries the original's cost and is left alone:
        // recomputing at today's average would undo a sale for a different figure than the one it
        // was recorded at, and the two would never net to zero.
        var totalCost = change.TotalCostPaisa;

        if (totalCost is null
            && change.MovementType == MovementType.Sale
            && change.ReversesMovementId is null)
        {
            totalCost = await SaleCostAsync(db, change, ct);
        }

        var now = DateTime.UtcNow;

        var movement = new StockMovement
        {
            InventoryItemId = change.InventoryItemId,
            StorageLocationId = change.StorageLocationId,
            MovementType = change.MovementType,
            QuantityBase = change.QuantityBase,
            QuantityEntered = change.QuantityEntered,
            EnteredUnitSnapshot = change.EnteredUnitSnapshot,
            UnitsPerPurchaseSnapshot = change.UnitsPerPurchaseSnapshot,
            BalanceAfterBase = newBalance,
            TotalCostPaisa = totalCost,
            UnitCostPaisa = totalCost is null
                ? null
                : totalCost.Value / Math.Abs(change.QuantityBase),
            StockBatchId = change.StockBatchId,
            StockTransferId = change.StockTransferId,
            OrderItemId = change.OrderItemId,
            PurchaseLineId = change.PurchaseLineId,
            PurchaseReturnLineId = change.PurchaseReturnLineId,
            Reason = change.Reason,
            ReversesMovementId = change.ReversesMovementId,
            Notes = Clean(change.Notes),
            CreatedByUserId = userId,
            CreatedAtUtc = now
        };

        db.Set<StockMovement>().Add(movement);

        stock.QuantityBase = newBalance;
        stock.UpdatedAtUtc = now;

        // Gated on the type, not merely on the presence of a cost. A sale now carries one, and
        // feeding it back would have the average chase itself every time food left the kitchen.
        if (movesAverage && change.TotalCostPaisa is not null)
        {
            await ApplyCostAsync(db, change, totalBefore, ct);
        }

        try
        {
            await db.SaveChangesAsync(ct);

            // After the save, so nothing is announced for a movement that rolls back, and only
            // on the way down — a delivery arriving can never put something below its level.
            if (change.QuantityBase < 0)
            {
                await RaiseIfCrossedAsync(db, change, stock, previousBalance, newBalance, ct);
            }

            return (OperationResult.Success, movement);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex,
                "Failed to write {Type} movement for item {ItemId} at location {LocationId}",
                change.MovementType, change.InventoryItemId, change.StorageLocationId);

            return (OperationResult.Fail(
                "MovementFailed", "Couldn't record that stock change. Try again."), null);
        }
    }

    /// <summary>
    /// Splits a negative change across batches, nearest expiry first.
    ///
    /// Only for items that track expiry — everything else goes straight to
    /// <see cref="ApplyAsync"/> with a null batch. Ordering is expiry ascending with nulls last,
    /// then received date, so a lot with no expiry is used only once the dated ones are gone.
    ///
    /// Best effort, deliberately. When a location's balance exceeds what its batches can supply —
    /// which only happens at a service point already running negative — the surplus is written
    /// with no batch at all. That is the honest record: stock left that nobody logged arriving,
    /// and it corrects itself the moment a real batch is received there.
    /// </summary>
    public async Task<OperationResult> ApplyFefoAsync(
        AppDbContext db, StockChange change, string userId, CancellationToken ct = default)
    {
        if (change.QuantityBase >= 0)
        {
            return (await ApplyAsync(db, change, userId, ct)).Result;
        }

        var tracked = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => i.Id == change.InventoryItemId)
            .Select(i => i.TracksExpiry)
            .FirstOrDefaultAsync(ct);

        if (!tracked)
        {
            return (await ApplyAsync(db, change, userId, ct)).Result;
        }

        var batches = await RemainingBatchesAsync(
            db, change.InventoryItemId, change.StorageLocationId, ct);

        var outstanding = -change.QuantityBase;   // positive from here on

        foreach (var batch in batches)
        {
            if (outstanding <= 0) break;

            var take = Math.Min(batch.Remaining, outstanding);

            var (result, _) = await ApplyAsync(
                db, change with { QuantityBase = -take, StockBatchId = batch.BatchId }, userId, ct);

            if (!result.Succeeded) return result;

            outstanding -= take;
        }

        if (outstanding <= 0) return OperationResult.Success;

        // Unbatched remainder. See the summary above — this is a record, not a failure.
        logger.LogInformation(
            "Item {ItemId} at location {LocationId}: {Quantity} consumed with no batch left to draw from",
            change.InventoryItemId, change.StorageLocationId, outstanding);

        return (await ApplyAsync(
            db, change with { QuantityBase = -outstanding, StockBatchId = null }, userId, ct)).Result;
    }

    /// <summary>
    /// Undoes a movement by writing its opposite, never by deleting it.
    ///
    /// The reversal carries the same type, the same batch and the opposite sign, with
    /// <c>reverses_movement_id</c> pointing back. Both check constraints waive their sign rule
    /// for a reversal row, and the unique index means a movement can be reversed once — so
    /// double-voiding a purchase fails on the database rather than on a flag someone forgot.
    /// </summary>
    public async Task<OperationResult> ReverseAsync(
        AppDbContext db, int movementId, string userId, CancellationToken ct = default)
    {
        var original = await db.Set<StockMovement>().AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == movementId, ct);

        if (original is null)
        {
            return OperationResult.Fail("NotFound", "That stock movement no longer exists.");
        }

        var already = await db.Set<StockMovement>().AsNoTracking()
            .AnyAsync(m => m.ReversesMovementId == movementId, ct);

        if (already) return OperationResult.Success;   // idempotent: already undone

        var (result, _) = await ApplyAsync(db, new StockChange(
            original.InventoryItemId,
            original.StorageLocationId,
            original.MovementType,
            -original.QuantityBase)
        {
            TotalCostPaisa = original.TotalCostPaisa,
            StockBatchId = original.StockBatchId,
            StockTransferId = original.StockTransferId,
            OrderItemId = original.OrderItemId,
            PurchaseLineId = original.PurchaseLineId,
            PurchaseReturnLineId = original.PurchaseReturnLineId,
            Reason = original.Reason,
            ReversesMovementId = original.Id,
            Notes = $"Reverses #{original.Id}"
        }, userId, ct);

        return result;
    }

    // ---- standalone operations ----

    /// <summary>
    /// Stock that was already in the building on installation day.
    ///
    /// Not a purchase: no supplier, no bill, nothing in any payables report. It carries a value
    /// so it sets the weighted average, which is why entering it as an adjustment is wrong —
    /// an adjustment moves quantity without cost, and every recipe would read zero until the
    /// first real delivery.
    ///
    /// Permitted only while the item has no other movement at that location.
    /// </summary>
    public async Task<OperationResult> OpeningAsync(
        int itemId,
        int locationId,
        decimal quantityBase,
        int valuePaisa,
        decimal? quantityEntered = null,
        DateOnly? expiryDate = null,
        string? batchCode = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        if (quantityBase <= 0) return OperationResult.Fail("BadQuantity", "Enter a quantity above zero.");
        if (valuePaisa < 0) return OperationResult.Fail("BadValue", "Enter a value of zero or more.");

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var item = await db.Set<InventoryItem>().AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == itemId, ct);

        if (item is null) return ItemNotFound;

        var used = await db.Set<StockMovement>().AsNoTracking()
            .AnyAsync(m => m.InventoryItemId == itemId && m.StorageLocationId == locationId, ct);

        if (used)
        {
            return OperationResult.Fail(
                "AlreadyMoved",
                "This item already has stock history here. Use a count correction instead.");
        }

        int? batchId = null;

        if (item.TracksExpiry)
        {
            if (expiryDate is null)
            {
                return OperationResult.Fail("ExpiryRequired", $"{item.Name} needs an expiry date.");
            }

            var batch = new StockBatch
            {
                InventoryItemId = itemId,
                BatchCode = Clean(batchCode),
                ExpiryDate = expiryDate,
                ReceivedOn = DateOnly.FromDateTime(DateTime.Now),
                CreatedAtUtc = DateTime.UtcNow
            };

            db.Set<StockBatch>().Add(batch);
            await db.SaveChangesAsync(ct);

            batchId = batch.Id;
        }

        var (result, _) = await ApplyAsync(db, new StockChange(
            itemId, locationId, MovementType.Opening, quantityBase)
        {
            QuantityEntered = quantityEntered,
            EnteredUnitSnapshot = item.PurchaseUnit,
            UnitsPerPurchaseSnapshot = item.UnitsPerPurchase,
            TotalCostPaisa = valuePaisa,
            StockBatchId = batchId,
            Notes = "Opening stock"
        }, userId, ct);

        if (!result.Succeeded) return result;

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }

    /// <summary>
    /// Moves stock between two locations: one header, two movements, one transaction.
    ///
    /// Blocked outright when the source holds less than asked for — including out of a service
    /// point. A transfer happens between rushes with the sacks in front of you, so there is no
    /// cost to stopping and no reason to let bad data through.
    ///
    /// There is no transfer void. A wrong transfer is corrected by transferring back, because
    /// the reversal of a transfer is a transfer, and a second mechanism would only create a case
    /// where the two disagree.
    /// </summary>
    public async Task<OperationResult> TransferAsync(
        int itemId,
        int fromLocationId,
        int toLocationId,
        decimal quantityBase,
        decimal? quantityEntered = null,
        string? notes = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        if (fromLocationId == toLocationId)
        {
            return OperationResult.Fail("SameLocation", "Pick two different locations.");
        }

        if (quantityBase <= 0)
        {
            return OperationResult.Fail("BadQuantity", "Enter a quantity above zero.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var item = await db.Set<InventoryItem>().AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == itemId, ct);

        if (item is null) return ItemNotFound;

        var locations = await db.Set<StorageLocation>().AsNoTracking()
            .Where(l => l.Id == fromLocationId || l.Id == toLocationId)
            .ToListAsync(ct);

        if (locations.Count != 2 || locations.Any(l => !l.IsActive))
        {
            return OperationResult.Fail("LocationInactive", "One of those locations isn't available.");
        }

        var transfer = new StockTransfer
        {
            InventoryItemId = itemId,
            FromStorageLocationId = fromLocationId,
            ToStorageLocationId = toLocationId,
            QuantityBase = quantityBase,
            QuantityEntered = quantityEntered,
            EnteredUnitSnapshot = item.PurchaseUnit,
            Notes = Clean(notes),
            CreatedByUserId = userId,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.Set<StockTransfer>().Add(transfer);
        await db.SaveChangesAsync(ct);

        // Out first: if the source is short, nothing has moved anywhere and the transaction
        // rolls back with the header included.
        var outLeg = new StockChange(itemId, fromLocationId, MovementType.TransferOut, -quantityBase)
        {
            QuantityEntered = quantityEntered,
            EnteredUnitSnapshot = item.PurchaseUnit,
            UnitsPerPurchaseSnapshot = item.UnitsPerPurchase,
            StockTransferId = transfer.Id
        };

        // For a tracked item the batches travel with the stock, so the out legs decide what the
        // in legs are: each batch taken from the source arrives at the destination as itself.
        var taken = new List<(int? BatchId, decimal Quantity)>();

        if (item.TracksExpiry)
        {
            var batches = await RemainingBatchesAsync(db, itemId, fromLocationId, ct);
            var outstanding = quantityBase;

            foreach (var batch in batches)
            {
                if (outstanding <= 0) break;

                var take = Math.Min(batch.Remaining, outstanding);
                taken.Add((batch.BatchId, take));
                outstanding -= take;
            }

            if (outstanding > 0)
            {
                return OperationResult.Fail(
                    "InsufficientStock",
                    $"Only {Quantity(quantityBase - outstanding)} of {item.Name} is there. Count it first.");
            }
        }
        else
        {
            taken.Add((null, quantityBase));
        }

        foreach (var (batchId, quantity) in taken)
        {
            var (outResult, _) = await ApplyAsync(
                db, outLeg with { QuantityBase = -quantity, StockBatchId = batchId }, userId, ct);

            if (!outResult.Succeeded) return outResult;

            var (inResult, _) = await ApplyAsync(db, new StockChange(
                itemId, toLocationId, MovementType.TransferIn, quantity)
            {
                QuantityEntered = quantityEntered,
                EnteredUnitSnapshot = item.PurchaseUnit,
                UnitsPerPurchaseSnapshot = item.UnitsPerPurchase,
                StockTransferId = transfer.Id,
                StockBatchId = batchId
            }, userId, ct);

            if (!inResult.Succeeded) return inResult;
        }

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }

    /// <summary>
    /// Stock thrown away, with a reason that reports can group by.
    ///
    /// Separate from an adjustment because "how much did we waste last month, and what was it
    /// worth" is a question the Owner will ask, and a free-text note cannot answer it.
    ///
    /// Never moves the average cost: the value thrown away is quantity × average and is reported,
    /// not deducted from the rate.
    /// </summary>
    public async Task<OperationResult> WasteAsync(
        int itemId,
        int locationId,
        decimal quantityBase,
        StockReason reason,
        string? notes = null,
        int? stockBatchId = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        if (quantityBase <= 0)
        {
            return OperationResult.Fail("BadQuantity", "Enter a quantity above zero.");
        }

        if (reason == StockReason.CountCorrection)
        {
            return OperationResult.Fail(
                "WrongReason", "A count correction isn't wastage. Use the count screen instead.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var item = await db.Set<InventoryItem>().AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == itemId, ct);

        if (item is null) return ItemNotFound;

        var change = new StockChange(itemId, locationId, MovementType.Wastage, -quantityBase)
        {
            EnteredUnitSnapshot = item.PurchaseUnit,
            UnitsPerPurchaseSnapshot = item.UnitsPerPurchase,
            Reason = reason,
            Notes = notes,
            StockBatchId = stockBatchId
        };

        // A named batch is the Owner pointing at the tray in front of him; without one, FEFO
        // picks the batch that was going to expire first anyway.
        var result = stockBatchId is null
            ? await ApplyFefoAsync(db, change, userId, ct)
            : (await ApplyAsync(db, change, userId, ct)).Result;

        if (!result.Succeeded) return result;

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }

    /// <summary>
    /// A physical count. The Owner enters what is actually there and the system writes the
    /// difference — never the difference directly, because nobody counts a discrepancy.
    ///
    /// The only movement type allowed either sign, and it never touches the average cost:
    /// the quantity changed, what it cost did not.
    /// </summary>
    public async Task<OperationResult> AdjustAsync(
        int itemId,
        int locationId,
        decimal countedBase,
        string? notes = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        if (countedBase < 0)
        {
            return OperationResult.Fail("BadQuantity", "A count can't be less than zero.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var item = await db.Set<InventoryItem>().AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == itemId, ct);

        if (item is null) return ItemNotFound;

        var current = await db.Set<InventoryStock>().AsNoTracking()
            .Where(s => s.InventoryItemId == itemId && s.StorageLocationId == locationId)
            .Select(s => (decimal?)s.QuantityBase)
            .FirstOrDefaultAsync(ct);

        if (current is null) return OperationResult.Fail(
            "NoStockRow", "That item isn't set up for this location. Refresh and try again.");

        var delta = countedBase - current.Value;

        // Counting exactly what the system already says is not an error and not a movement.
        // Writing a zero-quantity row would fail ck_movement_quantity_nonzero anyway.
        if (delta == 0) return OperationResult.Success;

        var (result, _) = await ApplyAsync(db, new StockChange(
            itemId, locationId, MovementType.Adjustment, delta)
        {
            EnteredUnitSnapshot = item.PurchaseUnit,
            UnitsPerPurchaseSnapshot = item.UnitsPerPurchase,
            Reason = StockReason.CountCorrection,
            Notes = Clean(notes) ?? $"Counted {Quantity(countedBase)}, system said {Quantity(current.Value)}"
        }, userId, ct);

        if (!result.Succeeded) return result;

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }


    // ============================================================================
    // ADD TO StockService, immediately after AdjustAsync.
    // AdjustAsync stays exactly as it is — it is still the right call for a single
    // row from the stock grid's ⋮ menu.
    // ============================================================================

    /// <summary>
    /// A physical count of a whole location: many items, one transaction.
    ///
    /// Correctness-wise this is the same as calling <see cref="AdjustAsync"/> in a loop — each
    /// row locks, validates and stamps its own balance either way. What it buys is that the
    /// count is one act. A browser closed halfway through twenty items otherwise leaves twelve
    /// corrections written and eight not, which is recoverable but leaves the Owner unsure
    /// whether he finished, and puts twelve loose adjustments in the history that read no
    /// differently from twelve ad-hoc corrections made on twelve different days.
    ///
    /// Rows where the count matches the system are skipped rather than written: nothing moved,
    /// and a zero-quantity movement would fail <c>ck_movement_quantity_nonzero</c> anyway.
    /// </summary>
    /// <returns>How many rows actually differed and were corrected.</returns>
    public async Task<(OperationResult Result, int Corrected)> CountAsync(
        int locationId,
        IReadOnlyList<(int ItemId, decimal CountedBase)> counts,
        string? notes = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return (OwnerOnly, 0);

        if (counts.Count == 0)
        {
            return (OperationResult.Fail("NothingCounted", "Enter at least one count."), 0);
        }

        if (counts.Any(c => c.CountedBase < 0))
        {
            return (OperationResult.Fail("BadQuantity", "A count can't be less than zero."), 0);
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var itemIds = counts.Select(c => c.ItemId).ToList();

        var items = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => itemIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, ct);

        var current = await db.Set<InventoryStock>().AsNoTracking()
            .Where(s => s.StorageLocationId == locationId && itemIds.Contains(s.InventoryItemId))
            .ToDictionaryAsync(s => s.InventoryItemId, s => s.QuantityBase, ct);

        var reason = Clean(notes);
        var corrected = 0;

        foreach (var (itemId, counted) in counts)
        {
            if (!items.TryGetValue(itemId, out var item)) return (ItemNotFound, 0);

            if (!current.TryGetValue(itemId, out var have))
            {
                return (OperationResult.Fail(
                    "NoStockRow", $"{item.Name} isn't set up for this location. Refresh and try again."), 0);
            }

            var delta = counted - have;
            if (delta == 0) continue;

            var (result, _) = await ApplyAsync(db, new StockChange(
                itemId, locationId, MovementType.Adjustment, delta)
            {
                EnteredUnitSnapshot = item.PurchaseUnit,
                UnitsPerPurchaseSnapshot = item.UnitsPerPurchase,
                Reason = StockReason.CountCorrection,
                Notes = reason ?? $"Counted {Quantity(counted)}, system said {Quantity(have)}"
            }, userId, ct);

            // One bad row rolls back the whole count. That is the point of doing it this way:
            // the Owner re-enters nothing, because nothing was half-applied.
            if (!result.Succeeded) return (result, 0);

            corrected++;
        }

        await tx.CommitAsync(ct);
        return (OperationResult.Success, corrected);
    }

    // ---- stock rows ----

    /// <summary>
    /// Creates the zero rows a new item needs, one per active location.
    ///
    /// <c>allows_negative</c> is copied from the location and never written again by application
    /// code — the composite FK cascades any later change. Called inside the caller's transaction
    /// so an item never exists without its rows, not even briefly.
    /// </summary>
    public static async Task EnsureRowsForItemAsync(
        AppDbContext db, int itemId, CancellationToken ct = default)
    {
        var existing = await db.Set<InventoryStock>().AsNoTracking()
            .Where(s => s.InventoryItemId == itemId)
            .Select(s => s.StorageLocationId)
            .ToListAsync(ct);

        var locations = await db.Set<StorageLocation>().AsNoTracking()
            .Where(l => l.IsActive && !existing.Contains(l.Id))
            .Select(l => new { l.Id, l.AllowsNegative })
            .ToListAsync(ct);

        foreach (var location in locations)
        {
            db.Set<InventoryStock>().Add(new InventoryStock
            {
                InventoryItemId = itemId,
                StorageLocationId = location.Id,
                AllowsNegative = location.AllowsNegative,
                QuantityBase = 0m
            });
        }
    }

    /// <summary>The mirror image: a new location needs a zero row for every active item.</summary>
    public static async Task EnsureRowsForLocationAsync(
        AppDbContext db, int locationId, CancellationToken ct = default)
    {
        var location = await db.Set<StorageLocation>().AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == locationId, ct);

        if (location is null) return;

        var existing = await db.Set<InventoryStock>().AsNoTracking()
            .Where(s => s.StorageLocationId == locationId)
            .Select(s => s.InventoryItemId)
            .ToListAsync(ct);

        var items = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => i.IsActive && !existing.Contains(i.Id))
            .Select(i => i.Id)
            .ToListAsync(ct);

        foreach (var itemId in items)
        {
            db.Set<InventoryStock>().Add(new InventoryStock
            {
                InventoryItemId = itemId,
                StorageLocationId = locationId,
                AllowsNegative = location.AllowsNegative,
                QuantityBase = 0m
            });
        }
    }

    /// <summary>
    /// Where recipes deduct from. Resolved by flag, never hard-coded — the whole point of making
    /// locations a table was that the Owner can move this.
    /// </summary>
    public static async Task<int?> SalesPointIdAsync(AppDbContext db, CancellationToken ct = default) =>
        await db.Set<StorageLocation>().AsNoTracking()
            .Where(l => l.IsSalesPoint)
            .Select(l => (int?)l.Id)
            .FirstOrDefaultAsync(ct);

    // ---- alerts ----

    /// <summary>
    /// Raises an alert when a balance has just crossed a level, and only then.
    ///
    /// "Crossed" means above the line before this movement and at or below it now. Testing the
    /// balance alone would fire on every ticket once an item is low, which is the fastest way to
    /// teach someone to dismiss alerts without reading them. This is the only place that knows
    /// both numbers, which is why the check lives here rather than anywhere tidier.
    ///
    /// Two levels, in the order of what they ask of the Owner: the room's own level first, since
    /// that is answered by carrying a sack across, then the item-wide reorder level, which means
    /// going to the market.
    /// </summary>
    private async Task RaiseIfCrossedAsync(
        AppDbContext db,
        StockChange change,
        InventoryStock stock,
        decimal previousBalance,
        decimal newBalance,
        CancellationToken ct)
    {
        try
        {
            var item = await db.Set<InventoryItem>().AsNoTracking()
                .Where(i => i.Id == change.InventoryItemId)
                .Select(i => new
                {
                    i.Name,
                    i.UnitsPerPurchase,
                    i.PurchaseUnit,
                    i.ReorderThresholdBase
                })
                .FirstOrDefaultAsync(ct);

            if (item is null) return;

            // Running out entirely is worth saying whatever the levels are set to — including
            // when no level was ever set.
            var ranOut = previousBalance > 0 && newBalance <= 0;

            if (stock.MinThresholdBase is decimal roomLevel
                && (ranOut || (previousBalance > roomLevel && newBalance <= roomLevel)))
            {
                var location = await db.Set<StorageLocation>().AsNoTracking()
                    .Where(l => l.Id == change.StorageLocationId)
                    .Select(l => l.Name)
                    .FirstOrDefaultAsync(ct);

                notifier.NotifyLow(new StockLowEvent(
                    change.InventoryItemId,
                    item.Name,
                    location,
                    Quantities.Text(Math.Max(newBalance, 0), item.UnitsPerPurchase, item.PurchaseUnit),
                    newBalance <= 0));

                return;
            }

            if (item.ReorderThresholdBase is not decimal reorderLevel)
            {
                // No item-wide level, but it has just hit zero somewhere. Worth one line.
                if (ranOut && stock.MinThresholdBase is null)
                {
                    notifier.NotifyChanged();
                }

                return;
            }

            // One sum across every room, and only reached when the room-level check did not
            // already fire — so it costs a query on the crossing, not on every movement.
            var totalAfter = await db.Set<InventoryStock>().AsNoTracking()
                .Where(s => s.InventoryItemId == change.InventoryItemId)
                .SumAsync(s => (decimal?)s.QuantityBase, ct) ?? 0m;

            var totalBefore = totalAfter - change.QuantityBase;

            if (totalBefore <= reorderLevel || totalAfter > reorderLevel)
            {
                notifier.NotifyChanged();
                return;
            }

            notifier.NotifyLow(new StockLowEvent(
                change.InventoryItemId,
                item.Name,
                null,
                Quantities.Text(Math.Max(totalAfter, 0), item.UnitsPerPurchase, item.PurchaseUnit),
                totalAfter <= 0));
        }
        catch (Exception ex)
        {
            // An alert is never worth failing a movement over. The stock is already correct; the
            // worst case is that nobody hears about it until the bell next refreshes.
            logger.LogWarning(ex,
                "Couldn't evaluate the stock alert for item {ItemId}", change.InventoryItemId);
        }
    }

    // ---- helpers ----

    private sealed record BatchRemaining(int BatchId, decimal Remaining);

    /// <summary>
    /// What is left of each batch at one location, nearest expiry first.
    ///
    /// Derived from the movement ledger rather than a cached column: a batch balance is read on
    /// the expiry screen and during FEFO selection only, at a few thousand rows, and deriving it
    /// means there is one number to be wrong about instead of two.
    /// </summary>
    private static async Task<List<BatchRemaining>> RemainingBatchesAsync(
        AppDbContext db, int itemId, int locationId, CancellationToken ct)
    {
        var balances = await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.StockBatchId != null
                        && m.InventoryItemId == itemId
                        && m.StorageLocationId == locationId)
            .GroupBy(m => m.StockBatchId!.Value)
            .Select(g => new { BatchId = g.Key, Remaining = g.Sum(m => m.QuantityBase) })
            .Where(x => x.Remaining > 0)
            .ToListAsync(ct);

        if (balances.Count == 0) return [];

        var ids = balances.Select(b => b.BatchId).ToList();

        var meta = await db.Set<StockBatch>().AsNoTracking()
            .Where(b => ids.Contains(b.Id))
            .Select(b => new { b.Id, b.ExpiryDate, b.ReceivedOn })
            .ToListAsync(ct);

        // Ordered in memory: "nulls last" is awkward to express in LINQ and this is a handful
        // of rows. Dated lots go first, soonest first; undated ones are used only afterwards.
        return meta
            .Join(balances, m => m.Id, b => b.BatchId, (m, b) => new { m.ExpiryDate, m.ReceivedOn, b.BatchId, b.Remaining })
            .OrderBy(x => x.ExpiryDate.HasValue ? 0 : 1)
            .ThenBy(x => x.ExpiryDate)
            .ThenBy(x => x.ReceivedOn)
            .ThenBy(x => x.BatchId)
            .Select(x => new BatchRemaining(x.BatchId, x.Remaining))
            .ToList();
    }

    /// <summary>
    /// Moving weighted average. Only opening, purchase and purchase return reach here — a sale,
    /// a transfer, wastage and a count change the quantity without changing what it cost.
    ///
    /// The average is per item, never per location: a transfer must not change the value of the
    /// business.
    /// </summary>
    /// <summary>
    /// What the food leaving on this movement cost, at the item's moving average.
    ///
    /// The average is the right basis rather than the batch's own rate: it is the number the
    /// purchase path already maintains as the value of what is on the shelf, so cost of sales
    /// computed from it reconciles with the stock valuation instead of drifting from it. Only
    /// some items track batches, and a margin whose basis changes per ingredient is worse than
    /// one that is consistently the average.
    ///
    /// Null when the item has never been costed — nothing has ever been bought, so there is no
    /// basis to quote. Recording zero there would report a hundred percent margin on food that
    /// was not free.
    /// </summary>
    private static async Task<int?> SaleCostAsync(
        AppDbContext db, StockChange change, CancellationToken ct)
    {
        var average = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => i.Id == change.InventoryItemId)
            .Select(i => i.AvgCostPerBasePaisa)
            .FirstOrDefaultAsync(ct);

        if (average <= 0) return null;

        // Positive, because ck_movement_cost_non_negative requires it. The negative quantity
        // beside it is what says the stock left, and readers take the sign from there.
        var cost = decimal.Round(average * Math.Abs(change.QuantityBase), 0);

        return cost >= int.MaxValue ? int.MaxValue : (int)cost;
    }

    private static async Task ApplyCostAsync(
        AppDbContext db, StockChange change, decimal totalBefore, CancellationToken ct)
    {
        var item = await db.Set<InventoryItem>().FirstOrDefaultAsync(i => i.Id == change.InventoryItemId, ct);
        if (item is null) return;

        var quantity = change.QuantityBase;
        var value = quantity < 0
            ? -change.TotalCostPaisa!.Value
            : change.TotalCostPaisa!.Value;

        // A negative total on hand carries no value worth averaging against, so treat it as
        // empty rather than letting it drag the rate below zero.
        var held = Math.Max(totalBefore, 0m);
        var denominator = held + quantity;

        if (denominator <= 0)
        {
            // Everything just left, or the arithmetic has nothing to stand on. For an incoming
            // movement fall back to what it cost; for an outgoing one leave the rate alone.
            if (quantity > 0)
            {
                item.AvgCostPerBasePaisa = value / quantity;
            }

            item.UpdatedAtUtc = DateTime.UtcNow;
            return;
        }

        var average = (held * item.AvgCostPerBasePaisa + value) / denominator;

        item.AvgCostPerBasePaisa = Math.Max(decimal.Round(average, 4), 0m);
        item.UpdatedAtUtc = DateTime.UtcNow;
    }

    /// <summary>
    /// The combinations the check constraints care about, refused in C# so the user gets a
    /// sentence rather than a constraint violation. Every rule here has a twin in the database;
    /// this is the friendly half, not the enforcing one.
    /// </summary>
    private static OperationResult? ValidateShape(StockChange change)
    {
        var costed = change.MovementType is MovementType.Opening
            or MovementType.Purchase or MovementType.PurchaseReturn;

        if (costed && change.TotalCostPaisa is null)
        {
            return OperationResult.Fail("MissingCost", $"A {Label(change.MovementType)} needs a value.");
        }

        // A sale may carry a cost, and normally does — ApplyAsync stamps it from the item's
        // moving average so gross margin is answerable at all. Optional rather than required,
        // because a sale of something never purchased has no basis to quote, and because every
        // sale taken before this existed has none recorded.
        if (!costed && change.MovementType != MovementType.Sale && change.TotalCostPaisa is not null)
        {
            return OperationResult.Fail("UnexpectedCost", $"A {Label(change.MovementType)} doesn't carry a cost.");
        }

        if (change.MovementType == MovementType.Wastage && change.Reason is null)
        {
            return OperationResult.Fail("ReasonRequired", "Pick a reason.");
        }

        if (change.Reason is not null
            && change.MovementType is not (MovementType.Wastage or MovementType.Adjustment))
        {
            return OperationResult.Fail("UnexpectedReason", $"A {Label(change.MovementType)} doesn't carry a reason.");
        }

        if (change.ReversesMovementId is not null) return null;

        var sign = change.MovementType switch
        {
            MovementType.Opening or MovementType.Purchase or MovementType.TransferIn => 1,
            MovementType.PurchaseReturn or MovementType.TransferOut
                or MovementType.Sale or MovementType.Wastage => -1,
            _ => 0
        };

        return sign switch
        {
            1 when change.QuantityBase < 0 =>
                OperationResult.Fail("WrongSign", $"A {Label(change.MovementType)} adds stock."),
            -1 when change.QuantityBase > 0 =>
                OperationResult.Fail("WrongSign", $"A {Label(change.MovementType)} removes stock."),
            _ => null
        };
    }

    private static OperationResult OwnerOnly =>
        OperationResult.Fail("Forbidden", "Only the owner can change stock.");

    private static OperationResult ItemNotFound =>
        OperationResult.Fail("ItemNotFound", "That item no longer exists. Refresh the page.");

    private static string Label(MovementType type) => type switch
    {
        MovementType.Opening => "opening entry",
        MovementType.Purchase => "purchase",
        MovementType.PurchaseReturn => "purchase return",
        MovementType.TransferIn => "transfer in",
        MovementType.TransferOut => "transfer out",
        MovementType.Sale => "sale",
        MovementType.Wastage => "wastage entry",
        _ => "count correction"
    };

    /// <summary>Trims trailing zeros so 4.500 reads as 4.5 in a message.</summary>
    private static string Quantity(decimal value) => value.ToString("0.###");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
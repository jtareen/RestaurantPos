using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Inventory;

/// <summary>What one deduction pass did. Informational — nothing on the order pad reacts to it.</summary>
public sealed record DeductionOutcome(
    bool Succeeded, int LinesProcessed, int MovementsWritten, string? Error = null)
{
    public static DeductionOutcome Nothing { get; } = new(true, 0, 0);
}

/// <summary>
/// Turns kitchen tickets into stock movements.
///
/// Runs after a KOT batch is stamped and committed, over every line of that order the kitchen
/// has seen and stock has not yet been taken for. Scoping it to "pending" rather than "this
/// batch" means a pass that failed earlier is picked up by the next print on the same order,
/// with no separate retry path to maintain — which is what <c>ix_order_item_pending_deduction</c>
/// exists for.
///
/// <b>This never blocks a ticket.</b> It runs in its own transaction, after the stamping has
/// committed, and a failure is logged rather than surfaced. Sales are never blocked on stock,
/// and that has to hold for the deduction machinery itself: a missing stock row or an
/// unconfigured sales point must not stop food being cooked. The guard column means the work is
/// simply still pending, and nothing is double-counted when it succeeds later.
///
/// <c>OrderItem.Quantity</c> is what gets deducted, not the billable quantity. A line the
/// kitchen was told to make consumed its ingredients whether or not the customer was charged —
/// which is also why a voided line never puts stock back.
/// </summary>
public sealed class SaleDeductionService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    StockService stock,
    ILogger<SaleDeductionService> logger)
{
    /// <summary>
    /// Deducts for every printed, not-yet-deducted line on one order.
    ///
    /// Safe to call repeatedly: <c>StockDeductedAtUtc</c> is stamped in the same transaction as
    /// the movements, so a second call finds nothing to do.
    /// </summary>
    public async Task<DeductionOutcome> DeductPendingAsync(
        int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var lines = await db.Set<OrderItem>()
            .Where(l => l.OrderId == orderId
                        && l.KotPrintedAtUtc != null
                        && l.StockDeductedAtUtc == null
                        && l.LineType != LineType.DealHeader)
            .OrderBy(l => l.LineNo)
            .ToListAsync(ct);

        if (lines.Count == 0) return DeductionOutcome.Nothing;

        var salesPointId = await StockService.SalesPointIdAsync(db, ct);

        if (salesPointId is null)
        {
            // Recoverable and worth shouting about: the Owner has no location flagged as the
            // sales point, so nothing can be deducted until he sets one. The lines stay pending.
            logger.LogError(
                "Order {OrderId}: no sales point is configured, so {Count} line(s) could not be deducted",
                orderId, lines.Count);

            return new DeductionOutcome(false, 0, 0, "No sales point is set up.");
        }

        var (userId, _) = await currentUser.GetAsync();

        // Falls back to whoever took the order. created_by_user_id answers "who took this out of
        // the kitchen", and on a retry from a background pass there is no signed-in user to ask.
        userId ??= await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Id == orderId)
            .Select(o => o.TakenByUserId)
            .FirstOrDefaultAsync(ct);

        if (string.IsNullOrEmpty(userId))
        {
            logger.LogError("Order {OrderId}: no user to attribute stock movements to", orderId);
            return new DeductionOutcome(false, 0, 0, "Couldn't attribute the deduction.");
        }

        // A variant that has since been hard-deleted leaves menu_item_variant_id null, and the
        // recipe went with it. Nothing to deduct, and nothing to be done about it — the line is
        // still stamped below so it stops being rescanned forever.
        var variantIds = lines
            .Where(l => l.MenuItemVariantId is not null)
            .Select(l => l.MenuItemVariantId!.Value)
            .Distinct()
            .ToList();

        var recipes = await db.Set<RecipeLine>().AsNoTracking()
            .Where(r => variantIds.Contains(r.MenuItemVariantId))
            .Select(r => new { r.MenuItemVariantId, r.InventoryItemId, r.QuantityBase })
            .ToListAsync(ct);

        var byVariant = recipes
            .GroupBy(r => r.MenuItemVariantId)
            .ToDictionary(g => g.Key, g => g.ToList());

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var now = DateTime.UtcNow;
        var movements = 0;

        foreach (var line in lines)
        {
            if (line.MenuItemVariantId is int variantId
                && byVariant.TryGetValue(variantId, out var recipe))
            {
                foreach (var ingredient in recipe)
                {
                    var quantity = ingredient.QuantityBase * line.Quantity;
                    if (quantity <= 0) continue;

                    var result = await stock.ApplyFefoAsync(db, new StockChange(
                        ingredient.InventoryItemId,
                        salesPointId.Value,
                        MovementType.Sale,
                        -quantity)
                    {
                        OrderItemId = line.Id
                    }, userId, ct);

                    if (!result.Succeeded)
                    {
                        // Nothing is stamped, so the whole order's pending lines are retried on
                        // the next print rather than half-deducted.
                        logger.LogError(
                            "Order {OrderId} line {LineNo}: deduction failed — {Error}",
                            orderId, line.LineNo, result.FirstMessage("unknown"));

                        return new DeductionOutcome(false, 0, 0, result.FirstMessage("Deduction failed."));
                    }

                    movements++;
                }
            }

            // Stamped whether or not the line had a recipe. A variant with no recipe deducts
            // nothing by design — recipes are optional — and leaving it unstamped would make
            // every future pass walk it again.
            line.StockDeductedAtUtc = now;
        }

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return new DeductionOutcome(true, lines.Count, movements);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Order {OrderId}: failed to commit stock deduction", orderId);
            return new DeductionOutcome(false, 0, 0, "Couldn't record the stock deduction.");
        }
    }

    /// <summary>
    /// Puts stock back for units cancelled off a line, where putting it back is honest.
    ///
    /// That is decided by <c>SendsToKitchen</c>, which is exactly the distinction needed here. A
    /// karahi was cooked the moment the ticket printed: cancelling it wastes the food and the
    /// ingredients are gone, so nothing returns. A sealed bottle was never opened — it goes back
    /// in the fridge, and pretending otherwise means the stock screen drifts a little further
    /// from the shelf every time a customer changes their mind.
    ///
    /// Done by reversing the sale movements and re-applying whatever is still standing, rather
    /// than by writing a positive sale. A positive sale is refused twice over — by ValidateShape
    /// and by ck_movement_sign — because a sale removes stock by definition. Reversal rows are
    /// the mechanism the schema provides for undoing one, and they waive the sign rule precisely
    /// because that is what they exist for.
    ///
    /// Reverse-then-reapply also handles a partial cancel without arithmetic: a movement can be
    /// reversed once and only as a whole, so taking all of it back and deducting the remainder
    /// lands on the right balance whether one unit was cancelled or five. The ledger reads
    /// truthfully too — the original sale was undone and replaced by a corrected one.
    ///
    /// Joins the caller's transaction: a void and its stock return are one decision and must not
    /// half-happen.
    /// </summary>
    /// <param name="quantity">Units being cancelled now, not the line's whole quantity.</param>
    public async Task<OperationResult> ReturnForVoidAsync(
        AppDbContext db, OrderItem line, int quantity, string userId, CancellationToken ct = default)
    {
        if (quantity <= 0) return OperationResult.Success;

        // The kitchen made it; the ingredients are spent whatever happens to the bill.
        if (line.SendsToKitchen) return OperationResult.Success;

        // Nothing was taken out yet, so there is nothing to put back. The pending pass will
        // deduct what is left of this line later, by which time VoidedQuantity is already set.
        if (line.StockDeductedAtUtc is null) return OperationResult.Success;

        if (line.MenuItemVariantId is not { } variantId) return OperationResult.Success;

        // Everything ever written for this line, so the already-reversed ones can be excluded. A
        // second partial cancel has to reverse the replacement movements, not the originals —
        // ReverseAsync is idempotent and would otherwise quietly do nothing.
        var movements = await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.OrderItemId == line.Id)
            .Select(m => new { m.Id, m.MovementType, m.ReversesMovementId })
            .ToListAsync(ct);

        var reversed = movements
            .Where(m => m.ReversesMovementId is not null)
            .Select(m => m.ReversesMovementId!.Value)
            .ToHashSet();

        var live = movements
            .Where(m => m.MovementType == MovementType.Sale
                && m.ReversesMovementId is null
                && !reversed.Contains(m.Id))
            .Select(m => m.Id)
            .ToList();

        foreach (var movementId in live)
        {
            var result = await stock.ReverseAsync(db, movementId, userId, ct);

            if (!result.Succeeded)
            {
                logger.LogError(
                    "Line {LineId}: couldn't reverse stock movement {MovementId} on void — {Error}",
                    line.Id, movementId, result.FirstMessage("unknown"));

                return result;
            }
        }

        // What the customer is still taking. The caller has not updated VoidedQuantity yet at
        // this point, so the units being cancelled now come off here.
        var remaining = line.Quantity - line.VoidedQuantity - quantity;

        if (remaining <= 0) return OperationResult.Success;

        var salesPointId = await StockService.SalesPointIdAsync(db, ct);

        if (salesPointId is null)
        {
            logger.LogError(
                "Line {LineId}: no sales point configured, so the remainder was not re-deducted",
                line.Id);

            return OperationResult.Success;
        }

        var recipe = await db.Set<RecipeLine>().AsNoTracking()
            .Where(r => r.MenuItemVariantId == variantId)
            .Select(r => new { r.InventoryItemId, r.QuantityBase })
            .ToListAsync(ct);

        foreach (var ingredient in recipe)
        {
            var amount = ingredient.QuantityBase * remaining;
            if (amount <= 0) continue;

            var result = await stock.ApplyFefoAsync(db, new StockChange(
                ingredient.InventoryItemId,
                salesPointId.Value,
                MovementType.Sale,
                -amount)
            {
                OrderItemId = line.Id
            }, userId, ct);

            if (!result.Succeeded)
            {
                logger.LogError(
                    "Line {LineId}: couldn't re-deduct the remainder after a void — {Error}",
                    line.Id, result.FirstMessage("unknown"));

                return result;
            }
        }

        return OperationResult.Success;
    }

    /// <summary>
    /// Takes stock out again for a counter line whose order is being restored from the recycle
    /// bin. Cancelling put the sealed bottle back on the shelf; restoring sends it to the table
    /// again, so the sale has to come back with it.
    ///
    /// Only when nothing is still deducted for the line. Cancelling ignores a failed reversal, so
    /// the original sale may still be standing — deducting again then would take the bottle out
    /// twice. Movements written here are ordinary sale movements on the line, so a later void
    /// reverses them through <see cref="ReturnForVoidAsync"/> like any other.
    ///
    /// Joins the caller's transaction: a restore and its stock are one decision.
    /// </summary>
    public async Task<OperationResult> RedeductForRestoreAsync(
        AppDbContext db, OrderItem line, string userId, CancellationToken ct = default)
    {
        // The kitchen's lines were never put back, so there is nothing to take out again.
        if (line.SendsToKitchen || line.IsVoided) return OperationResult.Success;

        // Never deducted in the first place. The pending pass will do it when it gets there.
        if (line.StockDeductedAtUtc is null) return OperationResult.Success;

        if (line.MenuItemVariantId is not { } variantId) return OperationResult.Success;

        var remaining = line.Quantity - line.VoidedQuantity;

        if (remaining <= 0) return OperationResult.Success;

        var movements = await db.Set<StockMovement>().AsNoTracking()
            .Where(m => m.OrderItemId == line.Id)
            .Select(m => new { m.Id, m.MovementType, m.ReversesMovementId })
            .ToListAsync(ct);

        var reversed = movements
            .Where(m => m.ReversesMovementId is not null)
            .Select(m => m.ReversesMovementId!.Value)
            .ToHashSet();

        var stillDeducted = movements.Any(m => m.MovementType == MovementType.Sale
            && m.ReversesMovementId is null
            && !reversed.Contains(m.Id));

        if (stillDeducted) return OperationResult.Success;

        var salesPointId = await StockService.SalesPointIdAsync(db, ct);

        if (salesPointId is null)
        {
            logger.LogError(
                "Line {LineId}: no sales point configured, so stock was not taken out on restore",
                line.Id);

            return OperationResult.Success;
        }

        var recipe = await db.Set<RecipeLine>().AsNoTracking()
            .Where(r => r.MenuItemVariantId == variantId)
            .Select(r => new { r.InventoryItemId, r.QuantityBase })
            .ToListAsync(ct);

        foreach (var ingredient in recipe)
        {
            var amount = ingredient.QuantityBase * remaining;
            if (amount <= 0) continue;

            var result = await stock.ApplyFefoAsync(db, new StockChange(
                ingredient.InventoryItemId,
                salesPointId.Value,
                MovementType.Sale,
                -amount)
            {
                OrderItemId = line.Id
            }, userId, ct);

            if (!result.Succeeded)
            {
                logger.LogError(
                    "Line {LineId}: couldn't take stock out again on restore — {Error}",
                    line.Id, result.FirstMessage("unknown"));

                return result;
            }
        }

        return OperationResult.Success;
    }

    /// <summary>
    /// Sweeps every order with lines still pending deduction.
    ///
    /// Not wired to anything yet. Worth calling from a menu item on the inventory screen — "some
    /// stock hasn't been counted out of the kitchen" is the kind of thing an Owner would rather
    /// fix with a button than a support call, and the query is exactly the filtered index.
    /// </summary>
    public async Task<DeductionOutcome> DeductAllPendingAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var orderIds = await db.Set<OrderItem>().AsNoTracking()
            .Where(l => l.KotPrintedAtUtc != null
                        && l.StockDeductedAtUtc == null
                        && l.LineType != LineType.DealHeader)
            .Select(l => l.OrderId)
            .Distinct()
            .ToListAsync(ct);

        if (orderIds.Count == 0) return DeductionOutcome.Nothing;

        var lines = 0;
        var movements = 0;
        string? firstError = null;

        foreach (var orderId in orderIds)
        {
            var outcome = await DeductPendingAsync(orderId, ct);

            lines += outcome.LinesProcessed;
            movements += outcome.MovementsWritten;

            // One stuck order should not stop the rest of the sweep.
            firstError ??= outcome.Error;
        }

        return new DeductionOutcome(firstError is null, lines, movements, firstError);
    }
}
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
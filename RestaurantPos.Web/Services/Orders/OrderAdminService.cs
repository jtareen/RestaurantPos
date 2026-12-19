using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Data.Identity;
using RestaurantPos.Web.Services.BusinessDays;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Inventory;
using RestaurantPos.Web.Services.Licensing;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>What a save did, so the caller knows whether the kitchen needs telling.</summary>
public sealed record SaveLinesOutcome(
    OperationResult Result, int OrderId, int Added, int Updated, int Removed)
{
    public bool Changed => Added > 0 || Updated > 0 || Removed > 0;
}

/// <summary>
/// Creating orders and changing what is on them.
///
/// The rule that shapes this whole file: **a line the kitchen has seen can only be voided; a
/// line it has not can be edited or deleted outright.** Deleting unprinted lines is what keeps
/// bills readable — if every fat-finger correction left a struck-through row, the receipt would
/// be unusable.
///
/// The first half of that rule is the owner's alone. A waiter can still edit and delete lines
/// the kitchen has not seen, on their own orders; once a KOT has printed for a line, only the
/// owner can cancel it.
/// </summary>
public sealed class OrderAdminService(
    IDbContextFactory<AppDbContext> factory,
    BusinessDayService businessDays,
    SaleDeductionService deductions,
    CurrentUser currentUser,
    LicenseService license,
    ILogger<OrderAdminService> logger)
{
    // ---- creation ----

    /// <summary>
    /// Creates an order and its first lines in one transaction. The order does not exist until
    /// this is called, so a cart abandoned halfway leaves nothing behind.
    /// </summary>
    public async Task<(OperationResult Result, int OrderId)> CreateAsync(
        OrderPlacement placement,
        IReadOnlyList<CartLine> lines,
        string? notes = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null)
        {
            return (OperationResult.Fail("Forbidden", "You're not signed in."), 0);
        }

        // Licensing: no new orders once the license has lapsed past its grace period. Everything
        // that finishes existing business (edits that only remove, voids, payment) stays open.
        if (license.BlockReason() is { } blocked)
        {
            return (OperationResult.Fail("Unlicensed", blocked), 0);
        }

        if (lines.Count == 0)
        {
            return (OperationResult.Fail("EmptyOrder", "Add at least one item first."), 0);
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var day = await db.Set<BusinessDay>()
            .FirstOrDefaultAsync(d => d.Status == BusinessDayStatus.Open, ct);

        if (day is null)
        {
            return (OperationResult.Fail(
                "NoOpenDay", "No business day is open. Start a new day first."), 0);
        }

        var placementCheck = await ValidatePlacementAsync(db, placement, null, ct);
        if (!placementCheck.Succeeded) return (placementCheck, 0);

        var settings = await db.Set<RestaurantSettings>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == 1, ct);

        if (settings is null)
        {
            return (OperationResult.Fail("NoSettings", "Restaurant settings are missing."), 0);
        }

        // A waiter's own order from their pad is theirs to serve, so it never needs the picker.
        // Owners and managers creating here are assigned at the till when they send it.
        var assignedWaiterId = settings.AssignWaiterToOrders
            && !isOwner && !await currentUser.IsManagerAsync()
                ? userId
                : null;

        var orderNum = await NextOrderNumAsync(db, day.Id, ct);

        var order = new CustomerOrder
        {
            BusinessDayId = day.Id,
            OrderNum = orderNum,
            OrderType = placement.OrderType,
            Status = OrderStatus.Pending,
            AreaId = placement.AreaId,
            DiningTableId = placement.TableId,
            TakenByUserId = userId,
            AssignedWaiterUserId = assignedWaiterId,
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
            CreatedAtUtc = DateTime.UtcNow,

            // Charges are snapshotted at creation. Changing the tax rate at 6pm never touches
            // a bill opened at 5pm, which is the entire point of storing them here.
            ServiceChargeType = settings.ServiceChargeType,
            ServiceChargeRate = settings.ServiceChargeRate,
            ServiceChargePaisa = settings.ServiceChargeType == ChargeType.Amount
                ? settings.ServiceChargeAmountPaisa ?? 0
                : 0,
            TaxType = settings.TaxType,
            TaxRate = settings.TaxRate,
            TaxPaisa = settings.TaxType == ChargeType.Amount ? settings.TaxAmountPaisa ?? 0 : 0
        };

        db.Set<CustomerOrder>().Add(order);

        var built = await BuildLinesAsync(db, lines, startLineNo: 1, ct);
        if (!built.Result.Succeeded) return (built.Result, 0);

        foreach (var line in built.Lines)
        {
            order.Items.Add(line);

            // A deal's components hang off the header's navigation, which fixes up
            // ParentOrderItemId but not OrderId. They have to be in the order's own collection
            // too, or they insert with order_id 0 and the foreign key rejects them.
            foreach (var component in line.Components)
            {
                order.Items.Add(component);
            }
        }

        OrderTotals.Apply(order, OrderTotals.Subtotal(order.Items));

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return (OperationResult.Success, order.Id);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Failed to create order");

            // ux_open_order_per_table is the one that realistically fires here: two devices
            // opened the same table in the same second.
            return (OperationResult.Fail(
                "CreateFailed", "Couldn't place that order. The table may have just been taken."), 0);
        }
    }

    /// <summary>
    /// Takes the row lock rather than reading MAX(order_num) + 1 — two tablets saving at the
    /// same moment would both read the same max and collide. Concurrent transactions serialise
    /// on this UPDATE.
    /// </summary>
    private static async Task<int> NextOrderNumAsync(AppDbContext db, int dayId, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<int>($"""
                UPDATE business_day
                SET next_order_num = next_order_num + 1
                WHERE id = {dayId}
                RETURNING next_order_num - 1 AS "Value"
                """)
            .ToListAsync(ct);

        return rows[0];
    }

    // ---- editing lines ----

    /// <summary>
    /// Reconciles the unprinted part of an order against the cart.
    ///
    /// Printed lines are untouched here by design — they are not in scope for this call at all.
    /// Removing one is <see cref="VoidLineAsync"/>, which is a different operation with a
    /// different consequence: a cancellation slip has to reach the kitchen.
    /// </summary>
    public async Task<SaveLinesOutcome> SaveLinesAsync(
        int orderId, IReadOnlyList<CartLine> cart, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null)
        {
            return new SaveLinesOutcome(
                OperationResult.Fail("Forbidden", "You're not signed in."), orderId, 0, 0, 0);
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var order = await db.Set<CustomerOrder>()
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null)
        {
            return new SaveLinesOutcome(
                OperationResult.Fail("NotFound", "That order no longer exists."), orderId, 0, 0, 0);
        }

        if (order.Status is OrderStatus.Completed or OrderStatus.Cancelled)
        {
            return new SaveLinesOutcome(
                OperationResult.Fail("Closed", "That order is closed."), orderId, 0, 0, 0);
        }

        var isManager = !isOwner && await currentUser.IsManagerAsync();

        // A waiter may edit their own orders throughout — a table asking for two more rotis
        // after the food arrives is completely normal, not an exception.
        if (!isOwner && !isManager && order.TakenByUserId != userId)
        {
            return new SaveLinesOutcome(
                OperationResult.Fail("Forbidden", "That's another waiter's order."), orderId, 0, 0, 0);
        }

        var editable = order.Items
            .Where(l => l.KotPrintedAtUtc is null && !l.IsVoided && l.ParentOrderItemId is null)
            .ToList();

        // A manager can add to any order but not take anything off it: once a line is saved,
        // removing it or lowering its quantity is the owner's call. Checked before anything is
        // changed, so a refused save leaves the order exactly as it was.
        if (isManager)
        {
            var dropsLine = editable.Any(l => !cart.Any(c => c.OrderItemId == l.Id));
            var lowersQuantity = cart.Any(c => c.OrderItemId is not null
                && editable.FirstOrDefault(l => l.Id == c.OrderItemId) is { } existing
                && c.Quantity < existing.Quantity);

            if (dropsLine || lowersQuantity)
            {
                return new SaveLinesOutcome(
                    OperationResult.Fail("Forbidden", "Only the owner can remove an item or reduce a quantity."),
                    orderId, 0, 0, 0);
            }
        }

        // Licensing: once lapsed, an open order can still shrink (a fat-finger correction, a dish
        // the table no longer wants) but not grow. Checked before anything is changed, so a
        // refused save leaves the order exactly as it was.
        if (license.BlockReason() is { } blocked)
        {
            var addsLines = cart.Any(c => c.OrderItemId is null);
            var raisesQuantity = cart.Any(c => c.OrderItemId is not null
                && editable.FirstOrDefault(l => l.Id == c.OrderItemId) is { } existing
                && c.Quantity > existing.Quantity);

            if (addsLines || raisesQuantity)
            {
                return new SaveLinesOutcome(
                    OperationResult.Fail("Unlicensed", blocked), orderId, 0, 0, 0);
            }
        }

        var keptIds = cart.Where(c => c.OrderItemId is not null).Select(c => c.OrderItemId!.Value).ToHashSet();

        var removed = 0;
        var updated = 0;

        foreach (var line in editable.Where(l => !keptIds.Contains(l.Id)))
        {
            // Hard delete: no flag, no reason, no audit. It is as if it was never tapped.
            // Components cascade with their header.
            db.Set<OrderItem>().Remove(line);
            removed++;
        }

        foreach (var draft in cart.Where(c => c.OrderItemId is not null))
        {
            var line = editable.FirstOrDefault(l => l.Id == draft.OrderItemId);
            if (line is null) continue;

            if (line.Quantity == draft.Quantity && (line.Notes ?? "") == (draft.Notes ?? "")) continue;

            line.Quantity = draft.Quantity;
            line.TotalPricePaisa = line.UnitPricePaisa * draft.Quantity;
            line.Notes = string.IsNullOrWhiteSpace(draft.Notes) ? null : draft.Notes.Trim();

            // A deal header's components scale with it, so the kitchen ticket stays truthful.
            foreach (var component in order.Items.Where(c => c.ParentOrderItemId == line.Id))
            {
                var perDeal = component.Quantity / Math.Max(line.Quantity, 1);
                component.Quantity = Math.Max(perDeal, 1) * draft.Quantity;
            }

            updated++;
        }

        var nextLineNo = order.Items.Count == 0 ? 1 : order.Items.Max(l => l.LineNo) + 1;
        var fresh = cart.Where(c => c.OrderItemId is null).ToList();

        var built = await BuildLinesAsync(db, fresh, nextLineNo, ct);

        if (!built.Result.Succeeded)
        {
            return new SaveLinesOutcome(built.Result, orderId, 0, 0, 0);
        }

        foreach (var line in built.Lines)
        {
            order.Items.Add(line);

            // Same reason as on create: the header's navigation sets ParentOrderItemId, but
            // only the order's own collection gives a component its OrderId.
            foreach (var component in line.Components)
            {
                order.Items.Add(component);
            }
        }

        var remaining = order.Items
            .Where(l => !db.Entry(l).State.Equals(EntityState.Deleted))
            .ToList();

        OrderTotals.Apply(order, OrderTotals.Subtotal(remaining));

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return new SaveLinesOutcome(
                OperationResult.Success, orderId,
                built.Lines.Count(l => l.LineType != LineType.DealComponent),
                updated, removed);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Failed to save lines on order {OrderId}", orderId);

            return new SaveLinesOutcome(
                OperationResult.Fail("SaveFailed", "Couldn't save those changes. Try again."),
                orderId, 0, 0, 0);
        }
    }

    /// <summary>
    /// Cancels some or all of a line the kitchen has already printed. Owner only.
    ///
    /// <paramref name="quantity"/> null, or equal to the line's own quantity, takes the whole
    /// line: it stays on the bill struck through and out of the subtotal. Anything less is a
    /// partial cancel — "make it 4 rotis instead of 5" — which leaves the line standing and
    /// charges for what is left.
    ///
    /// Either way the caller must print the cancellation slip that comes back. That slip is the
    /// difference between the software working and the food still arriving.
    ///
    /// The line's own <c>Quantity</c> never moves. It is what the kitchen was told to make and
    /// what stock was deducted for; only what the customer pays changes.
    ///
    /// Voiding a deal header voids its components with it, in the same transaction, and only in
    /// full — a partial deal is not a cancellation, it is redefining the deal.
    /// </summary>
    /// <returns>
    /// How many units this call took off, for the cancellation slip. 0 when nothing was taken.
    /// </returns>
    public async Task<(OperationResult Result, int Taken)> VoidLineAsync(
        int orderItemId, int? quantity, string? reason, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null) return (OperationResult.Fail("Forbidden", "You're not signed in."), 0);

        // Owner only. Cancelling something the kitchen has started takes it off the bill, and
        // that is not a waiter's decision.
        if (!isOwner)
        {
            return (OperationResult.Fail("Forbidden", "Only the owner can cancel an item."), 0);
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var line = await db.Set<OrderItem>()
            .Include(l => l.Order).ThenInclude(o => o.Items)
            .FirstOrDefaultAsync(l => l.Id == orderItemId, ct);

        if (line is null) return (OperationResult.Fail("NotFound", "That line no longer exists."), 0);

        var order = line.Order;

        if (order.Status is OrderStatus.Completed or OrderStatus.Cancelled)
        {
            return (OperationResult.Fail("Closed", "That order is closed."), 0);
        }

        if (line.LineType == LineType.DealComponent)
        {
            return (OperationResult.Fail(
                "ComponentVoid",
                "You can't remove one part of a deal. Void the whole deal and order the items separately."), 0);
        }

        if (line.IsVoided) return (OperationResult.Success, 0);

        if (line.KotPrintedAtUtc is null)
        {
            return (OperationResult.Fail(
                "NotPrinted", "The kitchen hasn't seen this yet — remove it from the cart instead."), 0);
        }

        var remaining = line.Quantity - line.VoidedQuantity;

        if (remaining <= 0)
        {
            return (OperationResult.Fail("AlreadyVoided", "That line has already been cancelled."), 0);
        }

        var take = Math.Clamp(quantity ?? remaining, 1, remaining);
        var now = DateTime.UtcNow;

        // A deal is all or nothing: its components would have to be scaled to match, and half a
        // Family Deal is a different product rather than a smaller one.
        if (line.LineType == LineType.DealHeader && take < remaining)
        {
            return (OperationResult.Fail(
                "PartialDeal",
                "A deal can only be cancelled whole. Cancel it and order the items separately."), 0);
        }

        var whole = line.VoidedQuantity + take >= line.Quantity;

        // Stock goes back only for things the kitchen never touched — a sealed bottle returns to
        // the fridge, a cooked karahi does not. Inside this transaction, because a void and its
        // stock return are one decision and must not half-happen.
        await deductions.ReturnForVoidAsync(db, line, take, userId, ct);

        if (whole)
        {
            Void(line, now, userId, reason);

            foreach (var component in order.Items.Where(c => c.ParentOrderItemId == line.Id && !c.IsVoided))
            {
                // A deal's components each answer for themselves: the drink in a meal deal comes
                // back, the burger does not.
                await deductions.ReturnForVoidAsync(db, component, component.Quantity, userId, ct);

                Void(component, now, userId, reason);
            }
        }
        else
        {
            // Partial: the line stands, the stamps record who and when, and IsVoided stays false
            // so every "is this still on the order" query keeps working unchanged.
            line.VoidedQuantity += take;
            line.VoidedAtUtc = now;
            line.VoidedByUserId = userId;
            line.VoidReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        }

        OrderTotals.Apply(order, OrderTotals.Subtotal(order.Items));

        // An order with nothing billable left should not sit at zero waiting to be paid.
        if (order.Items.Count > 0 && order.SubtotalPaisa == 0)
        {
            order.Status = OrderStatus.Cancelled;
            order.CancelledAtUtc = now;
            order.CancelledByUserId = userId;
            order.CancelReason = "All items voided";
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return (OperationResult.Success, take);

        static void Void(OrderItem item, DateTime now, string userId, string? reason)
        {
            item.IsVoided = true;
            item.VoidedAtUtc = now;
            item.VoidedByUserId = userId;
            item.VoidReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        }
    }

    // ---- order-level edits ----

    /// <summary>Owner only. Discount is applied per order, never per line.</summary>
    public async Task<OperationResult> SetDiscountAsync(
        int orderId, ChargeType type, decimal? rate, int amountPaisa, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        // The manager may discount at the till; removing one is the same call with type None.
        if (userId is null || (!isOwner && !await currentUser.IsManagerAsync()))
        {
            return OperationResult.Fail("Forbidden", "Only the owner can apply a discount.");
        }

        if (type == ChargeType.Percent && rate is not (>= 0 and <= 100))
        {
            return OperationResult.Fail("InvalidDiscount", "Enter a percentage between 0 and 100.");
        }

        if (type == ChargeType.Amount && amountPaisa < 0)
        {
            return OperationResult.Fail("InvalidDiscount", "Enter a valid amount.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>()
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null) return OperationResult.Fail("NotFound", "That order no longer exists.");

        if (order.Status is OrderStatus.Completed or OrderStatus.Cancelled)
        {
            return OperationResult.Fail("Closed", "That order is closed.");
        }

        order.DiscountType = type;

        // The shape check constraint wants a rate exactly when the type is percent.
        order.DiscountRate = type == ChargeType.Percent ? rate : null;
        order.DiscountPaisa = type == ChargeType.Amount ? amountPaisa : 0;

        OrderTotals.Apply(order, OrderTotals.Subtotal(order.Items));

        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }

    public async Task<OperationResult> SetNotesAsync(
        int orderId, string? notes, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>().FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null) return OperationResult.Fail("NotFound", "That order no longer exists.");

        if (order.Status is OrderStatus.Completed or OrderStatus.Cancelled)
        {
            return OperationResult.Fail("Closed", "That order is closed.");
        }

        order.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }

    /// <summary>
    /// Moves a live order to another table, another area, or to area-level.
    ///
    /// Area and table always move together in one transaction — the composite FK rejects a
    /// mismatch. <c>TakenByUserId</c> never changes: the waiter who took the order keeps it,
    /// even if they are not assigned to the new area.
    /// </summary>
    public async Task<OperationResult> MoveAsync(
        int orderId, int areaId, int? tableId, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null) return OperationResult.Fail("Forbidden", "You're not signed in.");

        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>().FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null) return OperationResult.Fail("NotFound", "That order no longer exists.");

        if (order.Status is OrderStatus.Completed or OrderStatus.Cancelled)
        {
            return OperationResult.Fail("Closed", "That order is closed.");
        }

        // A manager moves any order, like the owner.
        if (!isOwner && order.TakenByUserId != userId && !await currentUser.IsManagerAsync())
        {
            return OperationResult.Fail("Forbidden", "That's another waiter's order.");
        }

        // Take-away cannot become dine-in. Order type is immutable.
        if (order.OrderType == OrderType.TakeAway)
        {
            return OperationResult.Fail("TakeAway", "A take-away order can't be moved to a table.");
        }

        var check = await ValidatePlacementAsync(
            db, new OrderPlacement(OrderType.DineIn, areaId, tableId), orderId, ct);

        if (!check.Succeeded) return check;

        order.AreaId = areaId;
        order.DiningTableId = tableId;

        try
        {
            await db.SaveChangesAsync(ct);
            return OperationResult.Success;
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Move failed for order {OrderId}", orderId);
            return OperationResult.Fail("MoveFailed", "That table was taken a moment ago.");
        }
    }

    /// <summary>
    /// Changes which waiter a live order belongs to, or moves it to or from the counter (null).
    /// Owner only, managers included in the refusal: it decides whose settlement the bill lands
    /// in. Nothing is reprinted; later KOT batches and the bill carry the new name.
    /// </summary>
    public async Task<OperationResult> SetAssignedWaiterAsync(
        int orderId, string? waiterUserId, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can change this.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        // Off means the column is never written, which is what keeps every ticket as it was.
        if (!assignOn)
        {
            return OperationResult.Fail(
                "AssignOff", "Waiter assignment is turned off. Turn it on in Settings first.");
        }

        if (waiterUserId is not null && !await IsAssignableWaiterAsync(db, waiterUserId, ct))
        {
            return OperationResult.Fail("WaiterInvalid", "That waiter isn't available. Pick another.");
        }

        var order = await db.Set<CustomerOrder>().FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null) return OperationResult.Fail("NotFound", "That order no longer exists.");

        if (order.Status is OrderStatus.Completed or OrderStatus.Cancelled)
        {
            return OperationResult.Fail("Closed", "That order is closed.");
        }

        // A waiter's own order always prints under their name, so the counter would have no
        // visible effect. It can go to another waiter, not to the counter.
        if (waiterUserId is null
            && (await OrderWaiterName.WaiterIdsAsync(db, [order.TakenByUserId], ct)).Contains(order.TakenByUserId))
        {
            return OperationResult.Fail(
                "WaiterOwnOrder", "A waiter's own order can't go to the counter. Pick a waiter.");
        }

        if (order.AssignedWaiterUserId == waiterUserId) return OperationResult.Success;

        order.AssignedWaiterUserId = waiterUserId;

        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }

    // ---- helpers ----

    /// <summary>
    /// Active accounts in the Waiter role. The one definition shared by the picker's list and by
    /// every write that accepts a waiter, so the service never stores someone the picker would
    /// not have offered.
    /// </summary>
    internal static IQueryable<ApplicationUser> AssignableWaiters(AppDbContext db) =>
        from user in db.Users.AsNoTracking()
        join userRole in db.UserRoles on user.Id equals userRole.UserId
        join role in db.Roles on userRole.RoleId equals role.Id
        where role.Name == Roles.Waiter && user.IsActive
        select user;

    internal static Task<bool> IsAssignableWaiterAsync(
        AppDbContext db, string userId, CancellationToken ct) =>
        AssignableWaiters(db).AnyAsync(u => u.Id == userId, ct);

    private static async Task<OperationResult> ValidatePlacementAsync(
        AppDbContext db, OrderPlacement placement, int? excludeOrderId, CancellationToken ct)
    {
        if (placement.OrderType == OrderType.TakeAway)
        {
            return placement.AreaId is null && placement.TableId is null
                ? OperationResult.Success
                : OperationResult.Fail("BadPlacement", "A take-away order can't have a table.");
        }

        if (placement.AreaId is null)
        {
            // Counter mode: dine-in with no table and no area, carried out by the waiter. Only
            // allowed while the restaurant is in that mode, so Tables mode still insists on an area.
            if (placement.TableId is null && await IsCounterModeAsync(db, ct))
            {
                return OperationResult.Success;
            }

            return OperationResult.Fail("BadPlacement", "Pick an area first.");
        }

        var areaActive = await db.Set<Area>().AsNoTracking()
            .AnyAsync(a => a.Id == placement.AreaId && a.IsActive, ct);

        if (!areaActive) return OperationResult.Fail("AreaInactive", "That area isn't available.");

        if (placement.TableId is null) return OperationResult.Success;

        var table = await db.Set<DiningTable>().AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == placement.TableId, ct);

        if (table is null || !table.IsActive)
        {
            return OperationResult.Fail("TableInactive", "That table isn't available.");
        }

        if (table.AreaId != placement.AreaId)
        {
            return OperationResult.Fail("TableAreaMismatch", "That table is in a different area.");
        }

        var occupied = await db.Set<CustomerOrder>().AsNoTracking()
            .AnyAsync(o => o.DiningTableId == placement.TableId
                && o.Id != excludeOrderId
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled, ct);

        return occupied
            ? OperationResult.Fail("TableOccupied", "That table already has an open order.")
            : OperationResult.Success;
    }

    private static async Task<bool> IsCounterModeAsync(AppDbContext db, CancellationToken ct) =>
        await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.ServiceMode)
            .FirstOrDefaultAsync(ct) == ServiceMode.Counter;

    /// <summary>
    /// Turns cart drafts into ledger rows, snapshotting every field the row will ever need.
    /// Prices come from the catalog *now*; from this point the line stands alone and a later
    /// price change can never rewrite it.
    /// </summary>
    private static async Task<(OperationResult Result, List<OrderItem> Lines)> BuildLinesAsync(
        AppDbContext db, IReadOnlyList<CartLine> cart, int startLineNo, CancellationToken ct)
    {
        var result = new List<OrderItem>();

        if (cart.Count == 0) return (OperationResult.Success, result);

        var now = DateTime.UtcNow;
        var lineNo = startLineNo;

        var variantIds = cart.Where(c => c.Kind == CartLineKind.Item && c.VariantId is not null)
            .Select(c => c.VariantId!.Value).Distinct().ToList();

        var dealIds = cart.Where(c => c.Kind == CartLineKind.Deal && c.DealId is not null)
            .Select(c => c.DealId!.Value).Distinct().ToList();

        var variants = await db.Set<MenuItemVariant>().AsNoTracking()
            .Where(v => variantIds.Contains(v.Id))
            .Select(v => new
            {
                v.Id,
                v.NameEng,
                VariantNameUr = v.NameUr,
                v.PricePaisa,
                v.IsAvailable,
                v.MenuItemId,
                ItemName = v.MenuItem.NameEng,
                ItemNameUr = v.MenuItem.NameUr,
                v.MenuItem.SendsToKitchen,
                ItemLive = v.MenuItem.IsActive && v.MenuItem.IsAvailable
            })
            .ToDictionaryAsync(v => v.Id, ct);

        var deals = await db.Set<Deal>().AsNoTracking()
            .Where(d => dealIds.Contains(d.Id))
            .Select(d => new
            {
                d.Id,
                d.NameEng,
                DealNameUr = d.NameUr,
                d.PricePaisa,
                d.IsAvailable,
                Components = d.DealItems.Select(c => new
                {
                    c.MenuItemVariantId,
                    c.Quantity,
                    VariantName = c.MenuItemVariant.NameEng,
                    VariantNameUr = c.MenuItemVariant.NameUr,
                    c.MenuItemVariant.MenuItemId,
                    ItemName = c.MenuItemVariant.MenuItem.NameEng,
                    ItemNameUr = c.MenuItemVariant.MenuItem.NameUr,
                    c.MenuItemVariant.MenuItem.SendsToKitchen
                }).ToList()
            })
            .ToDictionaryAsync(d => d.Id, ct);

        foreach (var draft in cart)
        {
            if (draft.Quantity < 1)
            {
                return (OperationResult.Fail("BadQuantity", "Quantity must be at least 1."), []);
            }

            var notes = string.IsNullOrWhiteSpace(draft.Notes) ? null : draft.Notes.Trim();

            if (draft.Kind == CartLineKind.Item)
            {
                if (draft.VariantId is null || !variants.TryGetValue(draft.VariantId.Value, out var v))
                {
                    return (OperationResult.Fail(
                        "ItemGone", "Something in the cart is no longer on the menu. Refresh and try again."), []);
                }

                if (!v.IsAvailable || !v.ItemLive)
                {
                    return (OperationResult.Fail(
                        "ItemUnavailable", $"{v.ItemName} isn't available right now."), []);
                }

                result.Add(new OrderItem
                {
                    LineNo = lineNo++,
                    LineType = LineType.Item,
                    MenuItemId = v.MenuItemId,
                    MenuItemVariantId = v.Id,
                    VariantNameUrSnapshot = v.VariantNameUr,
                    ItemNameSnapshot = v.ItemName,
                    ItemNameUrSnapshot = v.ItemNameUr,
                    VariantNameSnapshot = v.NameEng,
                    SendsToKitchen = v.SendsToKitchen,
                    Quantity = draft.Quantity,
                    UnitPricePaisa = v.PricePaisa,
                    TotalPricePaisa = v.PricePaisa * draft.Quantity,
                    Notes = notes,
                    CreatedAtUtc = now
                });

                continue;
            }

            if (draft.DealId is null || !deals.TryGetValue(draft.DealId.Value, out var deal))
            {
                return (OperationResult.Fail(
                    "DealGone", "A deal in the cart is no longer on the menu. Refresh and try again."), []);
            }

            if (!deal.IsAvailable || deal.Components.Count == 0)
            {
                return (OperationResult.Fail(
                    "DealUnavailable", $"{deal.NameEng} isn't available right now."), []);
            }

            // One header carrying the bundle price, plus N zero-priced component rows. The
            // components must be real rows: inventory deduction walks every row carrying a
            // variant, and a deal that is later hard-deleted stays fully reconstructable.
            var header = new OrderItem
            {
                DealNameUrSnapshot = deal.DealNameUr,
                LineNo = lineNo++,
                LineType = LineType.DealHeader,
                DealId = deal.Id,
                DealNameSnapshot = deal.NameEng,
                SendsToKitchen = false,
                Quantity = draft.Quantity,
                UnitPricePaisa = deal.PricePaisa,
                TotalPricePaisa = deal.PricePaisa * draft.Quantity,
                Notes = notes,
                CreatedAtUtc = now
            };

            foreach (var component in deal.Components)
            {
                header.Components.Add(new OrderItem
                {
                    LineNo = lineNo++,
                    LineType = LineType.DealComponent,
                    MenuItemId = component.MenuItemId,
                    VariantNameUrSnapshot = component.VariantNameUr,
                    MenuItemVariantId = component.MenuItemVariantId,
                    ItemNameSnapshot = component.ItemName,
                    ItemNameUrSnapshot = component.ItemNameUr,
                    VariantNameSnapshot = component.VariantName,
                    SendsToKitchen = component.SendsToKitchen,
                    Quantity = component.Quantity * draft.Quantity,
                    UnitPricePaisa = 0,
                    TotalPricePaisa = 0,
                    CreatedAtUtc = now
                });
            }

            result.Add(header);
        }

        return (OperationResult.Success, result);
    }
}
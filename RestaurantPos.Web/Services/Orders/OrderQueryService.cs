using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// Reads only. Every write lives in <see cref="OrderAdminService"/> or
/// <see cref="OrderStatusService"/>.
///
/// All projections, never entities: a Blazor page holding a tracked row from a disposed context
/// is the classic Blazor Server bug, and <c>IDbContextFactory</c> means every context here is
/// disposed the moment the query returns.
/// </summary>
public sealed class OrderQueryService(IDbContextFactory<AppDbContext> factory)
{
    // ---- boards ----

    /// <summary>
    /// The owner's live board and the waiter's my-orders list, which are the same query with
    /// one filter between them.
    /// </summary>
    /// <param name="waiterId">Null for the owner's board; set to scope to one waiter's orders.</param>
    public async Task<IReadOnlyList<LiveOrderRow>> ListLiveAsync(
        string? waiterId = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Status != OrderStatus.Completed && o.Status != OrderStatus.Cancelled);

        if (waiterId is not null)
        {
            // A waiter can always see the orders they own, whatever their current area
            // assignment. Assignment governs where they may start *new* orders, nothing more.
            query = query.Where(o => o.TakenByUserId == waiterId);
        }

        // Ordered before projecting: EF cannot translate an OrderBy applied over a constructed
        // record, because the record's properties do not exist in SQL.
        return await Project(query.OrderBy(o => o.CreatedAtUtc)).ToListAsync(ct);
    }

    public async Task<LiveOrderRow?> GetRowAsync(int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await Project(db.Set<CustomerOrder>().AsNoTracking().Where(o => o.Id == orderId))
            .FirstOrDefaultAsync(ct);
    }

    private static IQueryable<LiveOrderRow> Project(IQueryable<CustomerOrder> query) =>
        query.Select(o => new LiveOrderRow(
            o.Id,
            o.OrderNum,
            o.Status,
            o.OrderStageId,
            o.OrderStage != null ? o.OrderStage.Name : null,
            o.OrderType,
            o.AreaId,
            o.Area != null ? o.Area.Name : null,
            o.DiningTableId,
            o.DiningTable != null ? o.DiningTable.Area.Prefix + o.DiningTable.Name : null,
            o.TakenByUserId,
            "",
            o.Items.Count(l => !l.IsVoided && l.LineType != LineType.DealComponent),
            o.TotalPaisa,
            o.CreatedAtUtc,
            o.ConfirmedAtUtc,

            // Drives the "new items" badge. Voided lines never count — they are removals, not
            // additions, and they print their own cancellation slip at the moment of voiding.
            o.Items.Count(l => !l.IsVoided && l.KotPrintedAtUtc == null),

            // The subset the kitchen would actually be told about.
            o.Items.Count(l => !l.IsVoided && l.KotPrintedAtUtc == null && l.SendsToKitchen),
            o.AssignedWaiterUserId));

    // ---- one order ----

    public async Task<OrderDetail?> GetDetailAsync(int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Id == orderId)
            .Select(o => new
            {
                o.Id,
                o.BusinessDayId,
                o.OrderNum,
                o.Status,
                o.OrderStageId,
                StageName = o.OrderStage != null ? o.OrderStage.Name : null,
                o.OrderType,
                o.AreaId,
                AreaName = o.Area != null ? o.Area.Name : null,
                o.DiningTableId,
                TableCode = o.DiningTable != null ? o.DiningTable.Area.Prefix + o.DiningTable.Name : null,
                o.TakenByUserId,
                o.AssignedWaiterUserId,
                o.Notes,
                o.SubtotalPaisa,
                o.DiscountType,
                o.DiscountRate,
                o.DiscountPaisa,
                o.ServiceChargeType,
                o.ServiceChargeRate,
                o.ServiceChargePaisa,
                o.TaxType,
                o.TaxRate,
                o.TaxPaisa,
                o.RoundingAdjustmentPaisa,
                o.TotalPaisa,
                o.IsVoided,
                o.CreatedAtUtc,
                o.CompletedAtUtc
            })
            .FirstOrDefaultAsync(ct);

        if (order is null) return null;

        var lines = await ListLinesAsync(db, orderId, ct);
        var takenBy = await ResolveNameAsync(db, order.TakenByUserId, ct);
        var assignedName = order.AssignedWaiterUserId is { } waiterId
            ? await ResolveNameAsync(db, waiterId, ct)
            : null;
        var creatorIsWaiter = (await OrderWaiterName.WaiterIdsAsync(db, [order.TakenByUserId], ct))
            .Contains(order.TakenByUserId);

        return new OrderDetail(
            order.Id, order.BusinessDayId, order.OrderNum, order.Status,
            order.OrderStageId, order.StageName, order.OrderType,
            order.AreaId, order.AreaName, order.DiningTableId, order.TableCode,
            order.TakenByUserId, takenBy, order.Notes,
            order.SubtotalPaisa, order.DiscountType, order.DiscountRate, order.DiscountPaisa,
            order.ServiceChargeType, order.ServiceChargeRate, order.ServiceChargePaisa,
            order.TaxType, order.TaxRate, order.TaxPaisa,
            order.RoundingAdjustmentPaisa, order.TotalPaisa,
            order.IsVoided, order.CreatedAtUtc, order.CompletedAtUtc, lines,
            order.AssignedWaiterUserId, assignedName, creatorIsWaiter);
    }

    public async Task<IReadOnlyList<OrderLineRow>> ListLinesAsync(
        int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await ListLinesAsync(db, orderId, ct);
    }

    private static async Task<IReadOnlyList<OrderLineRow>> ListLinesAsync(
        AppDbContext db, int orderId, CancellationToken ct)
    {
        return await db.Set<OrderItem>().AsNoTracking()
            .Where(l => l.OrderId == orderId)
            .OrderBy(l => l.LineNo)
            .Select(l => new OrderLineRow(
                l.Id,
                l.LineNo,
                l.LineType,
                l.ParentOrderItemId,
                l.MenuItemId,
                l.MenuItemVariantId,
                l.DealId,

                // Read from the snapshot, never from the catalog. A bill reprints with the name
                // it was printed with, even after the dish has been renamed or the size deleted.
                l.LineType == LineType.DealHeader
                    ? l.DealNameSnapshot!
                    : l.ItemNameSnapshot!,
                l.ItemNameUrSnapshot,
                l.VariantNameSnapshot,
                l.Quantity,
                l.UnitPricePaisa,
                l.TotalPricePaisa,
                l.Notes,
                l.KotPrintedAtUtc,
                l.KotBatchNo,
                l.IsVoided,
                l.VoidedQuantity,
                l.VoidReason))
            .ToListAsync(ct);
    }

    // ---- placement ----

    /// <summary>
    /// Tables in an area with their occupancy, for the order-taking grid. Occupancy is derived
    /// from the existence of a live order — there is deliberately no stored is_occupied column,
    /// because a stored flag desyncs the first time a process dies mid-transaction.
    /// </summary>
    public async Task<IReadOnlyList<TableTile>> ListTableTilesAsync(
        int areaId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var tables = await db.Set<DiningTable>().AsNoTracking()
            .Where(t => t.AreaId == areaId && t.IsActive)
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.Name)
            .Select(t => new { t.Id, t.AreaId, Code = t.Area.Prefix + t.Name })
            .ToListAsync(ct);

        // One query for the whole area rather than one per tile.
        var live = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.AreaId == areaId
                && o.DiningTableId != null
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled)
            .Select(o => new
            {
                TableId = o.DiningTableId!.Value,
                o.Id,
                o.OrderNum,
                o.Status,
                StageName = o.OrderStage != null ? o.OrderStage.Name : null,
                o.TotalPaisa,
                o.TakenByUserId,
                o.AssignedWaiterUserId
            })
            .ToListAsync(ct);

        var names = await ResolveNamesAsync(
            db, live.Select(o => o.TakenByUserId).Concat(live.Select(o => o.AssignedWaiterUserId).OfType<string>()), ct);
        var waiterIds = await OrderWaiterName.WaiterIdsAsync(db, live.Select(o => o.TakenByUserId), ct);

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        var byTable = live.ToDictionary(o => o.TableId);

        return tables
            .Select(t =>
            {
                if (!byTable.TryGetValue(t.Id, out var order))
                {
                    return new TableTile(
                        t.Id, t.AreaId, t.Code, false, null, null, null, null, null, null, null);
                }

                return new TableTile(
                    t.Id, t.AreaId, t.Code, true,
                    order.Id, order.OrderNum, order.Status, order.StageName, order.TotalPaisa,
                    order.TakenByUserId, names.GetValueOrDefault(order.TakenByUserId, ""),
                    OrderWaiterName.For(
                        order.AssignedWaiterUserId is { } id ? names.GetValueOrDefault(id, "") : null,
                        names.GetValueOrDefault(order.TakenByUserId, ""),
                        waiterIds.Contains(order.TakenByUserId),
                        assignOn));
            })
            .ToList();
    }

    /// <summary>
    /// Area-level orders: the overflow case, where a party is seated with no table free. An area
    /// holds unlimited concurrent orders, so these are a list rather than a single slot.
    /// </summary>
    public async Task<IReadOnlyList<AreaOrderTile>> ListAreaOrdersAsync(
        int areaId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var orders = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.AreaId == areaId
                && o.DiningTableId == null
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled)
            .OrderBy(o => o.CreatedAtUtc)
            .Select(o => new
            {
                o.Id,
                o.OrderNum,
                o.Status,
                StageName = o.OrderStage != null ? o.OrderStage.Name : null,
                o.TotalPaisa,
                o.TakenByUserId,
                o.AssignedWaiterUserId
            })
            .ToListAsync(ct);

        var names = await ResolveNamesAsync(
            db, orders.Select(o => o.TakenByUserId).Concat(orders.Select(o => o.AssignedWaiterUserId).OfType<string>()), ct);
        var waiterIds = await OrderWaiterName.WaiterIdsAsync(db, orders.Select(o => o.TakenByUserId), ct);

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        return orders
            .Select(o => new AreaOrderTile(
                o.Id, o.OrderNum, o.Status, o.StageName, o.TotalPaisa,
                o.TakenByUserId, names.GetValueOrDefault(o.TakenByUserId, ""),
                OrderWaiterName.For(
                    o.AssignedWaiterUserId is { } id ? names.GetValueOrDefault(id, "") : null,
                    names.GetValueOrDefault(o.TakenByUserId, ""),
                    waiterIds.Contains(o.TakenByUserId),
                    assignOn)))
            .ToList();
    }

    /// <summary>
    /// Areas this waiter may start new orders in. The owner sees them all. An area counts when
    /// only some of its tables are the waiter's; <see cref="GetWaiterReachAsync"/> says which.
    /// </summary>
    public async Task<IReadOnlyList<(int Id, string Name, string Prefix)>> ListAreasForUserAsync(
        string userId, bool isOwner, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<Area>().AsNoTracking().Where(a => a.IsActive);

        if (!isOwner)
        {
            query = query.Where(a => a.AreaWaiters.Any(w => w.WaiterId == userId)
                || a.DiningTables.Any(t => t.IsActive && t.TableWaiters.Any(w => w.WaiterId == userId)));
        }

        return await query
            .OrderBy(a => a.SortOrder)
            .ThenBy(a => a.Name)
            .Select(a => new ValueTuple<int, string, string>(a.Id, a.Name, a.Prefix))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Table assignment adds to area assignment and never takes away: a waiter with the area
    /// still sees all of it, including tables that have waiters of their own.
    /// </summary>
    public async Task<WaiterReach> GetWaiterReachAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var areaIds = await db.Set<AreaWaiter>().AsNoTracking()
            .Where(w => w.WaiterId == userId)
            .Select(w => w.AreaId)
            .ToListAsync(ct);

        var tableIds = await db.Set<DiningTableWaiter>().AsNoTracking()
            .Where(w => w.WaiterId == userId)
            .Select(w => w.DiningTableId)
            .ToListAsync(ct);

        return new WaiterReach(areaIds.ToHashSet(), tableIds.ToHashSet());
    }

    /// <summary>
    /// The waiters responsible for where an order is placed: the table's own if it has any,
    /// otherwise its area's. Deactivated waiters don't count, so a table whose only waiter has
    /// left goes back to its area.
    ///
    /// Empty means "offer everyone": the setting is off or doesn't apply, the order is take-away,
    /// or nobody is responsible. The last is what keeps an order from ever being stuck.
    /// </summary>
    public async Task<IReadOnlyList<AssignableWaiter>> ListResponsibleWaitersAsync(
        OrderPlacement placement, CancellationToken ct = default)
    {
        if (placement.OrderType == OrderType.TakeAway || placement.AreaId is not { } areaId) return [];

        await using var db = await factory.CreateDbContextAsync(ct);

        var applies = await db.Set<RestaurantSettings>().AsNoTracking()
            .AnyAsync(s => s.Id == 1
                && s.ShowOnlyTableWaiters
                && s.AssignWaiterToOrders
                && s.ServiceMode == ServiceMode.Tables, ct);

        if (!applies) return [];

        if (placement.TableId is { } tableId)
        {
            var own = await ActiveAsync(db.Set<DiningTableWaiter>()
                .Where(w => w.DiningTableId == tableId)
                .Select(w => w.WaiterId));

            if (own.Count > 0) return own;
        }

        return await ActiveAsync(db.Set<AreaWaiter>()
            .Where(w => w.AreaId == areaId)
            .Select(w => w.WaiterId));

        Task<List<AssignableWaiter>> ActiveAsync(IQueryable<string> assignedIds) =>
            OrderAdminService.AssignableWaiters(db)
                .Where(u => assignedIds.Contains(u.Id))
                .OrderBy(u => u.DisplayName)
                .ThenBy(u => u.Id)
                .Select(u => new AssignableWaiter(u.Id, u.DisplayName, u.WaiterCode))
                .ToListAsync(ct);
    }

    /// <summary>
    /// Who the waiter picker offers: every active waiter account, whether or not waiters can
    /// sign in. A restaurant whose waiters have no phones still assigns them.
    /// </summary>
    public async Task<IReadOnlyList<AssignableWaiter>> ListAssignableWaitersAsync(
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await OrderAdminService.AssignableWaiters(db)
            .OrderBy(u => u.DisplayName)
            .ThenBy(u => u.Id)
            .Select(u => new AssignableWaiter(u.Id, u.DisplayName, u.WaiterCode))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Whether this user holds the Waiter role. An order a waiter created is theirs, so
    /// confirming it never asks who is serving it.
    /// </summary>
    public async Task<bool> IsWaiterAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return (await OrderWaiterName.WaiterIdsAsync(db, [userId], ct)).Contains(userId);
    }

    public async Task<int?> FindLiveOrderForTableAsync(int tableId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.DiningTableId == tableId
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled)
            .Select(o => (int?)o.Id)
            .FirstOrDefaultAsync(ct);
    }

    // ---- held carts ----

    /// <summary>
    /// The name a held cart is listed under: the table code, the area, or the order type. Worked
    /// out the way order history names a placement, so the two read alike.
    /// </summary>
    public async Task<string> PlacementLabelAsync(OrderPlacement placement, CancellationToken ct = default)
    {
        if (placement.OrderType == OrderType.TakeAway) return "Take-away";
        if (placement.AreaId is null) return "Dine-in";

        await using var db = await factory.CreateDbContextAsync(ct);

        if (placement.TableId is { } tableId)
        {
            var table = await db.Set<DiningTable>().AsNoTracking()
                .Where(t => t.Id == tableId)
                .Select(t => t.Area.Prefix + t.Name)
                .FirstOrDefaultAsync(ct);

            if (table is not null) return table;
        }

        return await db.Set<Area>().AsNoTracking()
            .Where(a => a.Id == placement.AreaId)
            .Select(a => a.Name)
            .FirstOrDefaultAsync(ct) ?? "Dine-in";
    }

    /// <summary>
    /// Checks a held cart against the menu as it is now, by the same rules sending an order
    /// applies, so a restored cart can never offer what sending would refuse. Each line comes back
    /// with today's price, or with the reason it can't be sold.
    /// </summary>
    public async Task<IReadOnlyList<HeldLineCheck>> CheckHeldLinesAsync(
        IReadOnlyList<HeldCartLine> lines, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var variantIds = lines.Where(l => l.Kind == CartLineKind.Item && l.VariantId is not null)
            .Select(l => l.VariantId!.Value).Distinct().ToList();

        var dealIds = lines.Where(l => l.Kind == CartLineKind.Deal && l.DealId is not null)
            .Select(l => l.DealId!.Value).Distinct().ToList();

        var variants = await db.Set<MenuItemVariant>().AsNoTracking()
            .Where(v => variantIds.Contains(v.Id))
            .Select(v => new
            {
                v.Id,
                v.PricePaisa,
                Sellable = v.IsAvailable && v.MenuItem.IsActive && v.MenuItem.IsAvailable
            })
            .ToDictionaryAsync(v => v.Id, ct);

        var deals = await db.Set<Deal>().AsNoTracking()
            .Where(d => dealIds.Contains(d.Id))
            .Select(d => new
            {
                d.Id,
                d.PricePaisa,
                Sellable = d.IsAvailable && d.DealItems.Any()
            })
            .ToDictionaryAsync(d => d.Id, ct);

        return lines
            .Select(line =>
            {
                if (line.Kind == CartLineKind.Item)
                {
                    if (line.VariantId is null || !variants.TryGetValue(line.VariantId.Value, out var v))
                    {
                        return new HeldLineCheck(line, null, "no longer on the menu");
                    }

                    return v.Sellable
                        ? new HeldLineCheck(line, v.PricePaisa, null)
                        : new HeldLineCheck(line, null, "not available");
                }

                if (line.DealId is null || !deals.TryGetValue(line.DealId.Value, out var d))
                {
                    return new HeldLineCheck(line, null, "no longer on the menu");
                }

                return d.Sellable
                    ? new HeldLineCheck(line, d.PricePaisa, null)
                    : new HeldLineCheck(line, null, "not available");
            })
            .ToList();
    }

    // ---- menu, as the order pad sees it ----

    /// <summary>
    /// Only what can actually be ordered right now: active categories, active and available
    /// items, with at least one available size. The admin menu screen shows far more; this is
    /// the sellable subset.
    /// </summary>
    public async Task<IReadOnlyList<(int Id, string NameEng, string? NameUr)>> ListSellableCategoriesAsync(
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<MenuCategory>().AsNoTracking()
            .Where(c => c.IsActive && c.MenuItems.Any(i => i.IsActive && i.IsAvailable))
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.NameEng)
            .Select(c => new ValueTuple<int, string, string?>(c.Id, c.NameEng, c.NameUr))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<MenuTile>> ListSellableItemsAsync(
        int? categoryId, string? term, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<MenuItem>().AsNoTracking()
            .Where(i => i.IsActive && i.IsAvailable && i.MenuCategory.IsActive
                && i.Variants.Any(v => v.IsAvailable));

        if (categoryId is not null)
        {
            query = query.Where(i => i.MenuCategoryId == categoryId);
        }

        if (!string.IsNullOrWhiteSpace(term))
        {
            var pattern = $"%{term.Trim()}%";

            query = query.Where(i =>
                EF.Functions.ILike(i.NameEng, pattern) ||
                (i.NameUr != null && EF.Functions.ILike(i.NameUr, pattern)));
        }

        return await query
            .OrderBy(i => i.SortOrder)
            .ThenBy(i => i.NameEng)
            .Select(i => new MenuTile(
                i.Id,
                i.MenuCategoryId,
                i.NameEng,
                i.NameUr,
                i.ImagePath,

                // Counts and prices consider available sizes only, so a tile never offers a
                // picker holding one greyed-out option.
                i.Variants.Count(v => v.IsAvailable),
                i.Variants.Where(v => v.IsAvailable)
                    .OrderByDescending(v => v.IsDefault).ThenBy(v => v.SortOrder)
                    .Select(v => v.Id).FirstOrDefault(),
                i.Variants.Where(v => v.IsAvailable)
                    .OrderByDescending(v => v.IsDefault).ThenBy(v => v.SortOrder)
                    .Select(v => v.PricePaisa).FirstOrDefault(),
                i.Variants.Where(v => v.IsAvailable).Min(v => (int?)v.PricePaisa) ?? 0,
                i.Variants.Where(v => v.IsAvailable).Max(v => (int?)v.PricePaisa) ?? 0))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<VariantChoice>> ListVariantChoicesAsync(
        int itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<MenuItemVariant>().AsNoTracking()
            .Where(v => v.MenuItemId == itemId && v.IsAvailable)
            .OrderBy(v => v.SortOrder)
            .ThenBy(v => v.NameEng)
            .Select(v => new VariantChoice(
                v.Id, v.NameEng, v.NameUr, v.PricePaisa, v.IsDefault, v.IsAvailable))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DealTile>> ListSellableDealsAsync(
        string? term, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var query = db.Set<Deal>().AsNoTracking().Where(d => d.IsAvailable && d.DealItems.Any());

        if (!string.IsNullOrWhiteSpace(term))
        {
            var pattern = $"%{term.Trim()}%";

            query = query.Where(d =>
                EF.Functions.ILike(d.NameEng, pattern) ||
                (d.NameUr != null && EF.Functions.ILike(d.NameUr, pattern)));
        }

        return await query
            .OrderBy(d => d.SortOrder)
            .ThenBy(d => d.NameEng)
            .Select(d => new DealTile(
                d.Id,
                d.NameEng,
                d.NameUr,
                d.Description,
                d.ImagePath,
                d.PricePaisa,
                d.DealItems
                    .OrderBy(c => c.Id)
                    .Select(c => c.Quantity + " x " + c.MenuItemVariant.MenuItem.NameEng)
                    .ToList()))
            .ToListAsync(ct);
    }

    // ---- codes ----

    /// <summary>
    /// Whether the POS should offer the code box at all. A restaurant that never set a code
    /// should see the till exactly as it was.
    /// </summary>
    public async Task<bool> HasMenuCodesAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<MenuItemVariant>().AnyAsync(v => v.Code != null, ct)
            || await db.Set<Deal>().AnyAsync(d => d.Code != null, ct);
    }

    /// <summary>
    /// What a typed code means, or null when nothing holds it. A match that exists but cannot
    /// be sold right now comes back with <see cref="CodeMatch.IsSellable"/> false, so the till
    /// can say "off the menu" rather than "no such code" — the two need different fixes.
    ///
    /// Sellable follows the same rules as the menu grid, so a code can never add something the
    /// tiles would not show.
    /// </summary>
    /// <param name="code">Already normalised: upper-case and trimmed.</param>
    public async Task<CodeMatch?> FindByCodeAsync(string code, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var variant = await db.Set<MenuItemVariant>().AsNoTracking()
            .Where(v => v.Code == code)
            .Select(v => new CodeMatch(
                CartLineKind.Item,
                v.Id,
                v.MenuItemId,
                null,
                v.MenuItem.NameEng,
                v.MenuItem.NameUr,

                // Named only when the dish has a choice of sizes, as the tiles do: a single-size
                // dish added by tap carries no size name, and the two should read the same.
                v.MenuItem.Variants.Count(x => x.IsAvailable) > 1 ? v.NameEng : null,
                v.PricePaisa,
                new List<string>(),
                v.IsAvailable && v.MenuItem.IsActive && v.MenuItem.IsAvailable
                    && v.MenuItem.MenuCategory.IsActive))
            .FirstOrDefaultAsync(ct);

        if (variant is not null) return variant;

        return await db.Set<Deal>().AsNoTracking()
            .Where(d => d.Code == code)
            .Select(d => new CodeMatch(
                CartLineKind.Deal,
                null,
                null,
                d.Id,
                d.NameEng,
                d.NameUr,
                null,
                d.PricePaisa,
                d.DealItems
                    .OrderBy(c => c.Id)
                    .Select(c => c.Quantity + " x " + c.MenuItemVariant.MenuItem.NameEng)
                    .ToList(),
                d.IsAvailable && d.DealItems.Any()))
            .FirstOrDefaultAsync(ct);
    }

    // ---- names ----

    /// <summary>
    /// Waiter names for cards and tickets.
    ///
    /// <c>UserName</c> is used because it is the only display field Identity guarantees. If
    /// <c>ApplicationUser</c> carries a real display name, change it in these two methods and
    /// every screen picks it up.
    /// </summary>
    private static async Task<string> ResolveNameAsync(
        AppDbContext db, string userId, CancellationToken ct)
    {
        var name = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.UserName)
            .FirstOrDefaultAsync(ct);

        return name ?? "";
    }

    private static async Task<Dictionary<string, string>> ResolveNamesAsync(
        AppDbContext db, IEnumerable<string> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct().ToList();

        if (ids.Count == 0) return [];

        var rows = await db.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.UserName })
            .ToListAsync(ct);

        return rows.ToDictionary(u => u.Id, u => u.UserName ?? "");
    }

    /// <summary>Fills in the waiter names a projection cannot join to in one pass.</summary>
    public async Task<IReadOnlyList<LiveOrderRow>> WithNamesAsync(
        IReadOnlyList<LiveOrderRow> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0) return rows;

        await using var db = await factory.CreateDbContextAsync(ct);
        var names = await ResolveNamesAsync(db, rows.Select(r => r.TakenByUserId), ct);

        return rows
            .Select(r => r with { TakenByName = names.GetValueOrDefault(r.TakenByUserId, "") })
            .ToList();
    }

    /// <summary>
    /// <see cref="WithNamesAsync"/> plus <see cref="LiveOrderRow.WaiterName"/>, the name the
    /// KOT and bill carry, by the rule in <see cref="OrderWaiterName"/>.
    /// </summary>
    public async Task<IReadOnlyList<LiveOrderRow>> WithWaiterNamesAsync(
        IReadOnlyList<LiveOrderRow> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0) return rows;

        await using var db = await factory.CreateDbContextAsync(ct);

        var names = await ResolveNamesAsync(
            db, rows.Select(r => r.TakenByUserId).Concat(rows.Select(r => r.AssignedWaiterUserId).OfType<string>()), ct);
        var waiterIds = await OrderWaiterName.WaiterIdsAsync(db, rows.Select(r => r.TakenByUserId), ct);

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        return rows
            .Select(r =>
            {
                var creator = names.GetValueOrDefault(r.TakenByUserId, "");

                return r with
                {
                    TakenByName = creator,
                    WaiterName = OrderWaiterName.For(
                        r.AssignedWaiterUserId is { } id ? names.GetValueOrDefault(id, "") : null,
                        creator,
                        waiterIds.Contains(r.TakenByUserId),
                        assignOn)
                };
            })
            .ToList();
    }
}
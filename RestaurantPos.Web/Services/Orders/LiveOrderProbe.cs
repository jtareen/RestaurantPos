using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// The real probe. Swapping <c>NoLiveOrderProbe</c> for this in <c>Program.cs</c> is the moment
/// every catalog gate in the app starts actually biting — hiding a category, deleting a size,
/// deactivating a table all begin refusing while something is on a live bill.
///
/// "Live" has exactly one definition, and it is here so the table-occupancy check, the catalog
/// gates and the day-rollover gate can never drift apart:
/// <code>status NOT IN ('completed', 'cancelled')</code>
/// </summary>
public sealed class LiveOrderProbe(IDbContextFactory<AppDbContext> factory) : ILiveOrderProbe
{
    /// <summary>The one predicate. Everything else composes onto it.</summary>
    public static bool IsLive(OrderStatus status) =>
        status is not (OrderStatus.Completed or OrderStatus.Cancelled);

    public async Task<bool> AreaHasLiveOrdersAsync(int areaId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // AreaId covers both cases at once: a table-level order in this area carries it too,
        // because the composite FK forces table and area to agree.
        return await db.Set<CustomerOrder>().AsNoTracking()
            .AnyAsync(o => o.AreaId == areaId
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled, ct);
    }

    public async Task<bool> TableHasLiveOrderAsync(int tableId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<CustomerOrder>().AsNoTracking()
            .AnyAsync(o => o.DiningTableId == tableId
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled, ct);
    }

    public async Task<IReadOnlySet<int>> TablesWithLiveOrdersAsync(
        int areaId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var ids = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.AreaId == areaId
                && o.DiningTableId != null
                && o.Status != OrderStatus.Completed
                && o.Status != OrderStatus.Cancelled)
            .Select(o => o.DiningTableId!.Value)
            .Distinct()
            .ToListAsync(ct);

        return ids.ToHashSet();
    }

    public async Task<bool> MenuItemInLiveOrderAsync(int menuItemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Voided lines do not count. The line is struck through, excluded from the subtotal, and
        // nothing about it will be re-read from the catalog.
        return await db.Set<OrderItem>().AsNoTracking()
            .AnyAsync(l => l.MenuItemId == menuItemId
                && !l.IsVoided
                && l.Order.Status != OrderStatus.Completed
                && l.Order.Status != OrderStatus.Cancelled, ct);
    }

    public async Task<bool> VariantInLiveOrderAsync(int variantId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<OrderItem>().AsNoTracking()
            .AnyAsync(l => l.MenuItemVariantId == variantId
                && !l.IsVoided
                && l.Order.Status != OrderStatus.Completed
                && l.Order.Status != OrderStatus.Cancelled, ct);
    }

    public async Task<bool> MenuCategoryInLiveOrderAsync(int categoryId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<OrderItem>().AsNoTracking()
            .AnyAsync(l => l.MenuItem != null
                && l.MenuItem.MenuCategoryId == categoryId
                && !l.IsVoided
                && l.Order.Status != OrderStatus.Completed
                && l.Order.Status != OrderStatus.Cancelled, ct);
    }

    public async Task<int> CountLiveOrdersWithDealAsync(int dealId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Distinct orders, not lines: two Family Deals on one table is one open bill to wait for.
        return await db.Set<OrderItem>().AsNoTracking()
            .Where(l => l.DealId == dealId
                && !l.IsVoided
                && l.Order.Status != OrderStatus.Completed
                && l.Order.Status != OrderStatus.Cancelled)
            .Select(l => l.OrderId)
            .Distinct()
            .CountAsync(ct);
    }
}

/// <summary>
/// "Has this ever been sold." Only used to choose delete-confirmation wording, so it counts
/// across all history including cancelled orders — the question is whether the thing ever
/// appeared on a ticket, not whether it earned money.
/// </summary>
public sealed class OrderHistoryProbe(IDbContextFactory<AppDbContext> factory) : IOrderHistoryProbe
{
    public async Task<int> CountVariantSalesAsync(int variantId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<OrderItem>().AsNoTracking()
            .CountAsync(l => l.MenuItemVariantId == variantId && !l.IsVoided, ct);
    }

    public async Task<int> CountDealSalesAsync(int dealId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<OrderItem>().AsNoTracking()
            .CountAsync(l => l.DealId == dealId && !l.IsVoided, ct);
    }
}
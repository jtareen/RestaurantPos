using Microsoft.EntityFrameworkCore;
using MudBlazor;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Dashboard;
using RestaurantPos.Web.Services.Inventory;

namespace RestaurantPos.Web.Services.Notifications;

/// <summary>Everything wanting attention right now, in the three groups the bell shows.</summary>
public sealed record NotificationFeed(
    IReadOnlyList<AttentionItem> Orders,
    IReadOnlyList<AttentionItem> Buying,
    IReadOnlyList<AttentionItem> Expiring)
{
    public static NotificationFeed Empty { get; } = new([], [], []);

    public int Count => Orders.Count + Buying.Count + Expiring.Count;

    public bool IsEmpty => Count == 0;

    /// <summary>
    /// The loudest thing in the feed, which is what the badge colours itself from. An order
    /// waiting and a bottle expiring next week should not look the same on a bell.
    /// </summary>
    public AttentionLevel Level =>
        Orders.Concat(Buying).Concat(Expiring)
            .Select(i => i.Level)
            .DefaultIfEmpty(AttentionLevel.Info)
            .Max();
}

/// <summary>
/// Feeds the notification bell.
///
/// Reuses <see cref="AttentionItem"/> rather than inventing a shape, so every row renders through
/// the existing <c>AlertRow</c> and lands on a page where it can actually be dealt with — the
/// whole point of that component.
///
/// Capped per group. A bell is a glance, not a work queue: fifteen expiring batches behind a
/// popover is a report, and it has one.
/// </summary>
public sealed class NotificationService(
    IDbContextFactory<AppDbContext> factory,
    InventoryQueryService inventory)
{
    private const int PerGroup = 5;

    public async Task<NotificationFeed> BuildAsync(CancellationToken ct = default)
    {
        var orders = await PendingOrdersAsync(ct);
        var buying = await NeedsBuyingAsync(ct);
        var expiring = await ExpiringAsync(ct);

        return new NotificationFeed(orders, buying, expiring);
    }

    /// <summary>
    /// Orders the kitchen has not started. Pending only — once it is preparing, someone has it,
    /// and the board is where it belongs rather than a bell.
    /// </summary>
    private async Task<List<AttentionItem>> PendingOrdersAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var rows = await db.Set<CustomerOrder>().AsNoTracking()
            .Where(o => o.Status == OrderStatus.Pending && !o.IsVoided)
            .OrderBy(o => o.CreatedAtUtc)
            .Take(PerGroup)
            .Select(o => new
            {
                o.Id,
                o.OrderNum,
                o.CreatedAtUtc,
                o.OrderType,
                TableLabel = o.DiningTable != null
                    ? o.DiningTable.Area.Prefix + o.DiningTable.Name
                    : null,
                AreaName = o.Area != null ? o.Area.Name : null
            })
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        return rows
            .Select(o =>
            {
                var waited = (int)(now - o.CreatedAtUtc).TotalMinutes;

                var where = o.TableLabel
                            ?? o.AreaName
                            ?? (o.OrderType == OrderType.TakeAway ? "Take-away" : "Dine-in");

                return new AttentionItem(
                    // Ten minutes unstarted is a complaint forming, not a note for later.
                    waited >= 10 ? AttentionLevel.Critical : AttentionLevel.Warning,
                    Icons.Material.Outlined.ReceiptLong,
                    $"Order #{o.OrderNum} · {where}",
                    waited <= 0 ? "just now" : $"waiting {waited} min",
                    "/orders");
            })
            .ToList();
    }

    private async Task<List<AttentionItem>> NeedsBuyingAsync(CancellationToken ct)
    {
        var rows = await inventory.NeedsBuyingAsync(PerGroup, ct);

        return rows
            .Select(r => new AttentionItem(
                r.IsOutOfStock ? AttentionLevel.Critical : AttentionLevel.Warning,
                Icons.Material.Outlined.Inventory2,
                r.Name,
                r.IsOutOfStock ? "out of stock" : $"{r.TotalText} left",
                "/inventory/stock"))
            .ToList();
    }

    private async Task<List<AttentionItem>> ExpiringAsync(CancellationToken ct)
    {
        var batches = await inventory.BatchesAsync(onlyExpiring: true, ct: ct);
        var today = DateOnly.FromDateTime(DateTime.Now);

        return batches
            .Take(PerGroup)
            .Select(b =>
            {
                var days = b.DaysLeft(today);

                return new AttentionItem(
                    b.Status == ExpiryStatus.Expired ? AttentionLevel.Critical : AttentionLevel.Warning,
                    Icons.Material.Outlined.Schedule,
                    b.ItemName,
                    days switch
                    {
                        null => $"{b.RemainingText} in {b.LocationName}",
                        < 0 => $"expired {-days.Value} day{(days.Value == -1 ? "" : "s")} ago",
                        0 => "expires today",
                        _ => $"{days.Value} day{(days.Value == 1 ? "" : "s")} left"
                    },
                    "/inventory/stock");
            })
            .ToList();
    }
}
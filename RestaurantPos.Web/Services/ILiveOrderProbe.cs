namespace RestaurantPos.Web.Services;

/// <summary>
/// Every "is this in use right now?" gate in table management funnels through here.
///
/// The orders module does not exist yet, so <see cref="NoLiveOrderProbe"/> answers "no" to
/// everything and the gates are inert. When <c>customer_order</c> lands, write one real
/// implementation against it and change the DI registration — no page, no admin service,
/// and no gate has to be touched. Registering the real probe is what turns the rules on.
/// </summary>
public interface ILiveOrderProbe
{
    /// <summary>
    /// True if the area has any live order: table-level on any of its tables, or area-level.
    /// Both count — the lifecycle blocks deactivation on either.
    /// </summary>
    Task<bool> AreaHasLiveOrdersAsync(int areaId, CancellationToken ct = default);

    Task<bool> TableHasLiveOrderAsync(int tableId, CancellationToken ct = default);

    /// <summary>
    /// Ids of tables in this area currently holding a live order. One query for the grid
    /// rather than one per tile.
    /// </summary>
    Task<IReadOnlySet<int>> TablesWithLiveOrdersAsync(int areaId, CancellationToken ct = default);
}

/// <summary>Placeholder until the orders module exists. Every gate passes.</summary>
public sealed class NoLiveOrderProbe : ILiveOrderProbe
{
    private static readonly IReadOnlySet<int> Empty = new HashSet<int>();

    public Task<bool> AreaHasLiveOrdersAsync(int areaId, CancellationToken ct = default) =>
        Task.FromResult(false);

    public Task<bool> TableHasLiveOrderAsync(int tableId, CancellationToken ct = default) =>
        Task.FromResult(false);

    public Task<IReadOnlySet<int>> TablesWithLiveOrdersAsync(int areaId, CancellationToken ct = default) =>
        Task.FromResult(Empty);
}
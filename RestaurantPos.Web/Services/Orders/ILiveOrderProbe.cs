namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// Every "is this in use right now?" gate funnels through here — tables and menu alike.
///
/// The orders module does not exist yet, so <see cref="NoLiveOrderProbe"/> answers "no" to
/// everything and the gates are inert. When <c>customer_order</c> lands, write one real
/// implementation and change the DI registration. Nothing else moves.
/// </summary>
public interface ILiveOrderProbe
{
    // ---- tables ----

    /// <summary>Table-level orders on any table in the area, plus area-level orders.</summary>
    Task<bool> AreaHasLiveOrdersAsync(int areaId, CancellationToken ct = default);

    Task<bool> TableHasLiveOrderAsync(int tableId, CancellationToken ct = default);

    /// <summary>Ids of tables in this area currently holding a live order.</summary>
    Task<IReadOnlySet<int>> TablesWithLiveOrdersAsync(int areaId, CancellationToken ct = default);

    // ---- menu ----

    /// <summary>Any live order line pointing at this item, through any of its variants.</summary>
    Task<bool> MenuItemInLiveOrderAsync(int menuItemId, CancellationToken ct = default);

    Task<bool> VariantInLiveOrderAsync(int variantId, CancellationToken ct = default);

    /// <summary>
    /// Any live order line pointing at any item in this category. Hiding a category cascades to
    /// its items, so the gate has to be asked once for the whole group rather than per item.
    /// </summary>
    Task<bool> MenuCategoryInLiveOrderAsync(int categoryId, CancellationToken ct = default);

    /// <summary>
    /// A count rather than a bool: the composition-edit refusal names the number of open
    /// bills, which is what tells the owner whether to wait five minutes or an hour.
    /// </summary>
    Task<int> CountLiveOrdersWithDealAsync(int dealId, CancellationToken ct = default);
}

/// <summary>
/// How often a thing has ever been sold. Separate interface because it asks a different
/// question from <see cref="ILiveOrderProbe"/>: not "is this busy" but "did this ever matter".
/// Only used to choose confirmation wording before a hard delete.
/// </summary>
public interface IOrderHistoryProbe
{
    Task<int> CountVariantSalesAsync(int variantId, CancellationToken ct = default);

    Task<int> CountDealSalesAsync(int dealId, CancellationToken ct = default);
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

    public Task<bool> MenuItemInLiveOrderAsync(int menuItemId, CancellationToken ct = default) =>
        Task.FromResult(false);

    public Task<bool> VariantInLiveOrderAsync(int variantId, CancellationToken ct = default) =>
        Task.FromResult(false);

    public Task<bool> MenuCategoryInLiveOrderAsync(int categoryId, CancellationToken ct = default) =>
        Task.FromResult(false);

    public Task<int> CountLiveOrdersWithDealAsync(int dealId, CancellationToken ct = default) =>
        Task.FromResult(0);
}

/// <summary>
/// Placeholder. Zero sales everywhere, which is true today and gives every delete the plain
/// confirmation rather than the "sold N times" one.
/// </summary>
public sealed class NoOrderHistoryProbe : IOrderHistoryProbe
{
    public Task<int> CountVariantSalesAsync(int variantId, CancellationToken ct = default) =>
        Task.FromResult(0);

    public Task<int> CountDealSalesAsync(int dealId, CancellationToken ct = default) =>
        Task.FromResult(0);
}
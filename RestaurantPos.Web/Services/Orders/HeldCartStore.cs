using RestaurantPos.Web.Components.Common;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// One line of a held cart. A copy rather than the <see cref="CartLine"/> itself: a cart line is
/// mutable and owned by one page, and a held cart is read by every counter's circuit.
/// </summary>
public sealed record HeldCartLine(
    CartLineKind Kind,
    int? VariantId,
    int? MenuItemId,
    int? DealId,
    string DisplayName,
    string? NameUr,
    string? VariantName,
    int UnitPricePaisa,
    int Quantity,
    string? Notes,
    IReadOnlyList<string> ComponentLabels)
{
    public static HeldCartLine From(CartLine line) => new(
        line.Kind, line.VariantId, line.MenuItemId, line.DealId, line.DisplayName, line.NameUr,
        line.VariantName, line.UnitPricePaisa, line.Quantity, line.Notes, line.ComponentLabels);

    /// <summary>How the till names it in a message: "Karahi (Full)".</summary>
    public string Label =>
        string.IsNullOrWhiteSpace(VariantName) ? DisplayName : $"{DisplayName} ({VariantName})";
}

/// <summary>
/// A held line checked against today's menu: its current price when it can still be sold, or the
/// reason it can't.
/// </summary>
public sealed record HeldLineCheck(HeldCartLine Line, int? CurrentPricePaisa, string? Problem);

/// <summary>A new order's cart, parked while its customer decides. Never an order, never printed.</summary>
public sealed record HeldCart(
    Guid Id,
    OrderPlacement Placement,
    string PlacementLabel,
    string? Note,
    DateTime HeldAtUtc,
    string HeldBy,
    IReadOnlyList<HeldCartLine> Lines)
{
    public int ItemCount => Lines.Sum(l => l.Quantity);

    /// <summary>At the prices it was held at. Restoring re-prices against the menu.</summary>
    public int TotalPaisa => Lines.Sum(l => l.UnitPricePaisa * l.Quantity);

    public string TotalText => Money.Format(TotalPaisa);
}

/// <summary>
/// Held carts, shared by every counter.
///
/// A **singleton**, for the same reason as <c>OrderNotifier</c>: with two counters, a cart held at
/// one has to be pickable at the other, and only a shared object reaches both circuits.
///
/// In memory only, on purpose. A held cart is a customer standing at the counter, not a record;
/// it is gone when the app restarts, and the Held list says so.
///
/// Subscribers to <see cref="Changed"/> unsubscribe in <c>Dispose</c> and marshal through
/// <c>InvokeAsync</c>: handlers run on the thread of whoever held or took a cart.
/// </summary>
public sealed class HeldCartStore(ILogger<HeldCartStore> logger)
{
    private readonly Lock _gate = new();
    private readonly List<HeldCart> _carts = [];

    /// <summary>A cart was held, taken or removed. Counts and open lists reload.</summary>
    public event Action? Changed;

    public int Count
    {
        get
        {
            lock (_gate) return _carts.Count;
        }
    }

    /// <summary>Oldest first: the customer who has waited longest is at the top.</summary>
    public IReadOnlyList<HeldCart> List()
    {
        lock (_gate) return _carts.OrderBy(c => c.HeldAtUtc).ToList();
    }

    public void Hold(HeldCart cart)
    {
        lock (_gate) _carts.Add(cart);

        Raise();
    }

    /// <summary>
    /// Takes the cart out of the store, or returns null when it is already gone. Taking and
    /// removing are one step, so two counters can never both bring back the same cart.
    /// </summary>
    public HeldCart? TryTake(Guid id)
    {
        HeldCart? cart;

        lock (_gate)
        {
            cart = _carts.FirstOrDefault(c => c.Id == id);
            if (cart is not null) _carts.Remove(cart);
        }

        if (cart is not null) Raise();

        return cart;
    }

    public bool Remove(Guid id) => TryTake(id) is not null;

    // Every handler is called even if one throws, so one dead circuit can't leave the other
    // counter showing a stale count.
    private void Raise()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action)handler)();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A circuit failed to handle a held cart change");
            }
        }
    }
}

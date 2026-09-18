namespace RestaurantPos.Web.Services.Inventory;

/// <summary>An item that has just fallen to or below a level the Owner set.</summary>
/// <param name="AtLocation">
/// The room it crossed in, or null when it was the item-wide reorder level that was crossed.
/// </param>
public sealed record StockLowEvent(
    int InventoryItemId,
    string ItemName,
    string? AtLocation,
    string Quantity,
    bool IsOut)
{
    public string Message => IsOut
        ? $"{ItemName} is out of stock" + (AtLocation is null ? "" : $" in {AtLocation}")
        : $"{ItemName} is down to {Quantity}" + (AtLocation is null ? "" : $" in {AtLocation}");
}

/// <summary>
/// The live wire for stock, alongside <c>OrderNotifier</c> and for the same reason.
///
/// Registered as a **singleton**. Stock leaves the kitchen inside a waiter's circuit, but the
/// person who needs to hear about it is the Owner, sitting at a different machine — so the event
/// has to cross circuits, and only a singleton can. A scoped notifier would raise an alert into
/// the very circuit that already knows.
///
/// Subscribers unsubscribe in <c>Dispose</c> and marshal through <c>InvokeAsync</c>, exactly as
/// with orders: a singleton holding a dead component's handler is a leak that outlives every
/// navigation, and handlers run on the publisher's thread.
/// </summary>
public class InventoryNotifier
{
    /// <summary>
    /// Something crossed its alert level on the way down.
    ///
    /// Raised on the crossing only, never on every write below the line — a busy kitchen writes
    /// a movement per ticket, and a toast per ticket would train the Owner to dismiss them all.
    /// </summary>
    public event Action<StockLowEvent>? StockLow;

    /// <summary>
    /// Stock moved at all. The notification bell reloads its counts; nothing else listens,
    /// because every screen that shows stock is already reloaded by the action that changed it.
    /// </summary>
    public event Action? StockChanged;

    public void NotifyLow(StockLowEvent e)
    {
        StockLow?.Invoke(e);
        StockChanged?.Invoke();
    }

    public void NotifyChanged() => StockChanged?.Invoke();
}
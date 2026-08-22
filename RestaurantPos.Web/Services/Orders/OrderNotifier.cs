using RestaurantPos.Data.Enums;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>What happened, in the shape every subscriber needs to decide whether to care.</summary>
public sealed record OrderEvent(
    int OrderId,
    int OrderNum,
    OrderStatus Status,
    string PlacementLabel,
    string TakenByUserId,
    string Message);

/// <summary>
/// The live wire between circuits.
///
/// Registered as a **singleton**, which is what makes this work across users at all: a waiter's
/// phone and the owner's PC are separate Blazor circuits, but they share this one object, so
/// raising an event on one reaches subscribers on the other. A scoped notifier would only ever
/// talk to itself.
///
/// No SignalR hub of its own is needed — Blazor Server already holds a live SignalR connection
/// per circuit, and re-rendering after an event pushes down that existing connection. A hub
/// would only be worth adding if a non-Blazor client ever needed the same feed.
///
/// Two rules for subscribers:
/// <list type="bullet">
///   <item>Always unsubscribe in <c>Dispose</c>. A singleton holding a reference to a dead
///         component's handler is a leak that survives every page navigation.</item>
///   <item>Always marshal through <c>InvokeAsync</c>. Handlers run on the publisher's thread,
///         not the subscriber's renderer.</item>
/// </list>
/// </summary>
public class OrderNotifier
{
    /// <summary>A waiter sent a new order. The owner's board grows a card in Pending.</summary>
    public event Action<OrderEvent>? OrderPlaced;

    /// <summary>
    /// An existing order gained or lost lines. Only raised once the kitchen has already seen
    /// the order — edits during Pending are ordinary order-taking and are not worth a toast.
    /// </summary>
    public event Action<OrderEvent>? OrderModified;

    /// <summary>Any status transition, including cancellation and completion.</summary>
    public event Action<OrderEvent>? OrderStatusChanged;

    /// <summary>
    /// Anything at all changed about the live set. Boards subscribe to this and reload; the
    /// three specific events above exist for the toasts, which need to know *what* happened.
    /// </summary>
    public event Action? BoardChanged;

    public void NotifyPlaced(OrderEvent e)
    {
        OrderPlaced?.Invoke(e);
        BoardChanged?.Invoke();
    }

    public void NotifyModified(OrderEvent e)
    {
        OrderModified?.Invoke(e);
        BoardChanged?.Invoke();
    }

    public void NotifyStatusChanged(OrderEvent e)
    {
        OrderStatusChanged?.Invoke(e);
        BoardChanged?.Invoke();
    }

    /// <summary>For changes with no single order behind them — a day rollover, a bulk cancel.</summary>
    public void NotifyBoardChanged() => BoardChanged?.Invoke();

    /// <summary>
    /// Kept so the existing <c>MainLayout</c> subscription keeps compiling. New code should use
    /// the typed events above.
    /// </summary>
    public event Action<string>? OrderPlacedMessage;

    public void NotifyOrderPlaced(string message) => OrderPlacedMessage?.Invoke(message);
}
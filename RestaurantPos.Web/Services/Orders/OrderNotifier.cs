namespace RestaurantPos.Web.Services.Orders;

public class OrderNotifier
{
    public event Action<string>? OrderPlaced;
    public void NotifyOrderPlaced(string message) => OrderPlaced?.Invoke(message);
}
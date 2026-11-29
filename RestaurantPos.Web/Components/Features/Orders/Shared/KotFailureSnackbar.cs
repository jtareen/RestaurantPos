using MudBlazor;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Components.Features.Orders.Shared;

/// <summary>
/// The warning shown when some kitchens' tickets did not print, with a Retry that prints only
/// those kitchens again. Shared by the counter and the board so both say the same thing.
///
/// Uses only circuit-scoped services, never the page that raised it: the counter navigates
/// straight after sending, and the Retry has to keep working after that page has gone.
/// </summary>
public static class KotFailureSnackbar
{
    /// <param name="message">The full warning, already worded by the caller.</param>
    public static void ShowKotFailure(
        this ISnackbar snackbar,
        OrderStatusService status,
        ILogger logger,
        int orderId,
        KotOutcome kot,
        string message)
    {
        // Nothing to retry against without a batch and a failed kitchen; say it as before.
        if (kot.BatchNo == 0 || kot.Failures.Count == 0)
        {
            snackbar.Add(message, Severity.Warning);
            return;
        }

        var kitchens = kot.Failures.Select(f => f.KitchenStationId).ToList();

        snackbar.Add(message, Severity.Warning, config =>
        {
            // Stays up until acted on: a Retry that vanishes after a few seconds leaves the
            // kitchen without its ticket and nobody aware of it.
            config.RequireInteraction = true;
            config.Action = "Retry";
            config.ActionColor = Color.Inherit;
            config.OnClick = _ => RetryAsync(snackbar, status, logger, orderId, kot.BatchNo, kitchens);
        });
    }

    private static async Task RetryAsync(
        ISnackbar snackbar,
        OrderStatusService status,
        ILogger logger,
        int orderId,
        int batchNo,
        IReadOnlyCollection<int?> kitchens)
    {
        try
        {
            var (result, kot) = await status.RetryKotAsync(orderId, batchNo, kitchens);

            if (!result.Succeeded)
            {
                snackbar.Add(result.FirstMessage("Couldn't send those to the kitchen."), Severity.Error);
                return;
            }

            if (kot.Print.Succeeded)
            {
                snackbar.Add("KOT printed.", Severity.Success);
                return;
            }

            snackbar.ShowKotFailure(status, logger, orderId, kot,
                $"Still couldn't reach the kitchen printer — {kot.Print.Error}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "KOT retry failed for order {OrderId} batch {Batch}", orderId, batchNo);
            snackbar.Add("That didn't work. Try again.", Severity.Error);
        }
    }
}

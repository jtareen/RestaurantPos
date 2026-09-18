using RestaurantPos.Web.Services.Reports;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// The shopping list as 80 mm paper.
///
/// The only report here that is not read but <em>used</em> — it goes in a pocket to the market.
/// So it carries what is needed standing in front of a supplier and nothing else: the item, how
/// short it is, and what it cost last time. No values, no totals, no margins.
///
/// Grouped by supplier, because that is the order the errand happens in.
/// </summary>
public static class ShoppingListDocument
{
    public static PrintDocument Build(
        IReadOnlyList<ShoppingRow> rows, string restaurantName, DateTime printedAtLocal)
    {
        var document = new PrintDocument(
            PrintRole.Bill,
            "Shopping list",
            $"shopping-list-{printedAtLocal:yyyy-MM-dd}");

        document
            .Text(restaurantName, PrintAlign.Center, bold: true)
            .Text("SHOPPING LIST", PrintAlign.Center, bold: true, scale: TextScale.Tall)
            .Text(printedAtLocal.ToString("dddd, dd MMM yyyy HH:mm"), PrintAlign.Center)
            .Rule();

        if (rows.Count == 0)
        {
            document
                .Space()
                .Text("Nothing is running low.", PrintAlign.Center)
                .Space(3);

            return document;
        }

        // Unassigned items land last under their own heading rather than being dropped — an
        // ingredient with no usual supplier is exactly the one likely to be forgotten.
        var groups = rows
            .GroupBy(r => r.SupplierName)
            .OrderBy(g => g.Key is null ? 1 : 0)
            .ThenBy(g => g.Key);

        foreach (var group in groups)
        {
            document
                .Space()
                .Text(group.Key ?? "No usual supplier", PrintAlign.Left, bold: true)
                .Rule('-');

            foreach (var row in group.OrderBy(r => r.Name))
            {
                // A box to tick. The list is worked through by hand and half of it will be
                // bought before the rest.
                document.Text($"[ ] {row.Name}");

                var detail = row.IsOut
                    ? "OUT OF STOCK"
                    : $"have {row.OnHandText}";

                if (row.ShortBase > 0)
                {
                    detail += $" · short {row.ShortText}";
                }

                document.Text("    " + detail);

                if (row.LastCostText is not null)
                {
                    document.Text(
                        $"    last {row.LastCostText}" +
                        (row.LastBoughtOn is DateOnly on ? $" on {on:dd/MM}" : ""));
                }
            }
        }

        document
            .Rule()
            .Cols("Items to buy", rows.Count.ToString(), bold: true)
            .Space(3);

        return document;
    }
}
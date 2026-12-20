using System.Globalization;

namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// Amounts as they appear on paper: no currency symbol on every row, two decimals, thousands
/// separated, right-aligned by the column layout.
///
/// Presentation only. Every figure it formats was calculated by the shared totals helper;
/// nothing in this file rounds, adds or derives anything.
/// </summary>
internal static class PrintMoney
{
    public static string Amount(int paisa) =>
        (paisa / 100m).ToString("N2", CultureInfo.InvariantCulture);
}

/// <summary>
/// Which language leads on **item names**. Everything structural on a ticket — labels, totals,
/// banners, headers — is always English, because that is what makes a ticket scannable and
/// nobody reads "Subtotal" for meaning anyway.
///
/// Two rules, in this order:
/// <list type="number">
///   <item>No Urdu name on the item, English is used. Always, whatever the setting.</item>
///   <item>Urdu primary, the Urdu name leads and English follows underneath when
///         <see cref="ShowSecondary"/> is on.</item>
/// </list>
/// </summary>
public sealed record PrintLanguageOptions(PrintLanguage Primary, bool ShowSecondary)
{
    public bool UrduFirst => Primary == PrintLanguage.Urdu;
}

/// <summary>
/// A name resolved for one language, split into the part that gets shaped and the part that
/// stays Latin.
/// </summary>
/// <param name="UrduText">
/// Null when this line prints in English — either because English leads, or because the item
/// has no Urdu name. The caller passes it straight to <c>UrduRow</c>, which handles null by
/// printing <paramref name="English"/> instead.
/// </param>
/// <param name="LatinSuffix">
/// An English variant name riding alongside an Urdu item name. Kept out of the shaped run
/// deliberately: a Latin word inside Urdu text is a bidirectional run, and reordering one
/// correctly is the sort of thing that looks fine in testing and comes out backwards on a
/// customer's bill.
/// </param>
internal readonly record struct PrintName(string? UrduText, string English, string? LatinSuffix);

internal static class NameResolver
{
    public static PrintName Resolve(
        string name,
        string? nameUr,
        string? variantName,
        string? variantNameUr,
        PrintLanguageOptions language)
    {
        var english = Compose(name, variantName);

        if (!language.UrduFirst || string.IsNullOrWhiteSpace(nameUr))
        {
            return new PrintName(null, english, null);
        }

        // An Urdu variant name joins the shaped run; an English one waits outside it.
        if (!string.IsNullOrWhiteSpace(variantNameUr))
        {
            return new PrintName($"{nameUr} ({variantNameUr})", english, null);
        }

        var suffix = string.IsNullOrWhiteSpace(variantName) ? null : $" ({variantName})";

        return new PrintName(nameUr, english, suffix);
    }

    /// <summary>The other language's name, or null when there isn't one worth a second line.</summary>
    public static string? Secondary(
        PrintName resolved, string? nameUr, string? variantNameUr, PrintLanguageOptions language)
    {
        if (!language.ShowSecondary) return null;

        // Urdu led: the English name is the second line.
        if (resolved.UrduText is not null) return resolved.English;

        // English led: the Urdu name is, when the item has one.
        if (language.UrduFirst || string.IsNullOrWhiteSpace(nameUr)) return null;

        return string.IsNullOrWhiteSpace(variantNameUr) ? nameUr : $"{nameUr} ({variantNameUr})";
    }

    public static string Compose(string name, string? variantName) =>
        string.IsNullOrWhiteSpace(variantName) ? name : $"{name} ({variantName})";
}

public static class KotDocumentBuilder
{
    public static PrintDocument Build(KotPrintModel model, PrintLanguageOptions language)
    {
        var description = model.IsCancellation
            ? $"Cancellation KOT #{model.OrderNum}"
            : model.IsRestored
                ? $"Restored KOT #{model.OrderNum}"
                : $"KOT #{model.OrderNum} batch {model.BatchNo}";

        var slug = model.IsCancellation
            ? $"kot-{model.OrderNum}-cancel"
            : model.IsRestored
                ? $"kot-{model.OrderNum}-restored"
                : $"kot-{model.OrderNum}-b{model.BatchNo}";

        // Only named kitchens add to these, so the default kitchen's ticket keeps the description
        // and file name it has always had.
        if (model.KitchenName is { Length: > 0 })
        {
            description += $" ({model.KitchenName})";
            slug += $"-k{model.KitchenStationId}";
        }

        // Its own name, so on a file printer a duplicate sits beside the original ticket rather
        // than replacing it.
        if (model.IsReprint && !model.IsCancellation)
        {
            description += " (duplicate)";
            slug += "-dup";
        }

        var document = new PrintDocument(PrintRole.Kot, description, slug);

        if (model.IsCancellation)
        {
            document
                .Rule('*')
                .Text("*** CANCELLED ***", PrintAlign.Center, bold: true, scale: TextScale.Large)
                .Rule('*');
        }
        else if (model.IsRestored)
        {
            // Answers a CANCELLED slip the kitchen already has, so it is just as loud: without it
            // the cook reads this as a duplicate of food they were told to stop making.
            document
                .Rule('*')
                .Text("*** RESTORED ***", PrintAlign.Center, bold: true, scale: TextScale.Large)
                .Rule('*');
        }
        else if (model.IsReprint)
        {
            // As loud as the cancellation banner and in the same place. A duplicate the cook takes
            // for a new ticket is a second karahi nobody ordered.
            document
                .Rule('*')
                .Text("*** DUPLICATE ***", PrintAlign.Center, bold: true, scale: TextScale.Large)
                .Rule('*');
        }

        // Which kitchen the ticket belongs to, at the size of the bill number, so a ticket left
        // at the wrong station is obvious from across the pass.
        if (model.KitchenName is { Length: > 0 })
        {
            document.Text(model.KitchenName, PrintAlign.Center, bold: true, scale: TextScale.Large);
        }

        // Bill number and destination stacked and centred, both in the largest type the roll
        // carries. These are the two things read from across the pass, and at double size they
        // do not share a line comfortably — a long area name would push the number off the paper.
        document
            .Text($"Bill # {model.OrderNum}", PrintAlign.Center, bold: true, scale: TextScale.Large)
            .Text(LocationLine(model), PrintAlign.Center, bold: true, scale: TextScale.Large)
            .Rule()
            .Cols(model.TakenBy, $"Batch {model.BatchNo}")
            .Cols($"Type: {model.OrderTypeLabel}", model.PrintedAtLocal.ToString("HH:mm"))
            .Rule();

        foreach (var entry in model.Entries)
        {
            WriteEntry(document, entry, language);
        }

        document.Rule();

        if (!string.IsNullOrWhiteSpace(model.OrderNotes))
        {
            document.Text($"Order note: {model.OrderNotes}", bold: true).Rule();
        }

        return document;
    }

    private static void WriteEntry(
        PrintDocument document, KotPrintEntry entry, PrintLanguageOptions language)
    {
        if (entry.IsDeal)
        {
            // The deal's own name is a label, not a thing to cook, so it sits at ordinary size
            // under the items it groups. It prints once — the components no longer each carry
            // a copy of it.
            WriteRow(document, entry, language, indent: 0, scale: TextScale.Normal, urduScale: 1f);

            foreach (var component in entry.Components)
            {
                WriteRow(document, component, language, indent: 4, scale: TextScale.Tall, urduScale: 1.25f);
            }

            return;
        }

        WriteRow(document, entry, language, indent: 0, scale: TextScale.Tall, urduScale: 1.25f);
    }

    private static void WriteRow(
        PrintDocument document,
        KotPrintEntry entry,
        PrintLanguageOptions language,
        int indent,
        TextScale scale,
        float urduScale)
    {
        var name = NameResolver.Resolve(
            entry.Name, entry.NameUr, entry.VariantName, entry.VariantNameUr, language);

        // Quantity on the right, where it sits on every other row. A cook scanning a column of
        // counts should not have to find them in a different place per line.
        document.UrduRow(
            name.UrduText,
            name.English,
            latinSuffix: name.LatinSuffix,
            value: $"x{entry.Quantity}",
            indent: indent,
            bold: true,
            scaleFactor: urduScale,
            fallbackScale: scale);

        var secondary = NameResolver.Secondary(name, entry.NameUr, entry.VariantNameUr, language);

        if (secondary is not null)
        {
            document.UrduRow(
                name.UrduText is null ? secondary : null,
                name.UrduText is null ? entry.Name : secondary,
                indent: indent + 2);
        }

        if (!string.IsNullOrWhiteSpace(entry.Notes))
        {
            document.Text($"   >> {entry.Notes}", bold: true);
        }
    }

    private static string LocationLine(KotPrintModel model)
    {
        if (model.TableLabel is { Length: > 0 })
        {
            return model.AreaName is { Length: > 0 }
                ? $"{model.AreaName} - {model.TableLabel}"
                : model.TableLabel;
        }

        if (model.AreaName is { Length: > 0 }) return model.AreaName;

        return model.OrderTypeLabel;
    }
}

public static class BillDocumentBuilder
{
    // The client's own footer. Constants rather than settings: it is Quetech's credit on
    // Quetech's software, not something the restaurant edits.
    internal const string DeveloperCredit = "developed by: Quetech Solutions";
    internal const string DeveloperSite = "www.quetechsol.com";
    internal const string DeveloperPhone = "0339-6969005";

    public static PrintDocument Build(BillPrintModel model, PrintLanguageOptions language)
    {
        var document = new PrintDocument(
            PrintRole.Bill,
            $"{(model.IsProforma ? "Proforma" : "Bill")} #{model.OrderNum}",
            $"bill-{model.OrderNum}{(model.IsProforma ? "-proforma" : "")}");

        document.Image(model.Logo);

        document.Text(model.RestaurantName, PrintAlign.Center, bold: true, scale: TextScale.Wide);

        if (!string.IsNullOrWhiteSpace(model.Address))
        {
            document.Text(model.Address!, PrintAlign.Center);
        }

        if (!string.IsNullOrWhiteSpace(model.Phone))
        {
            document.Text(model.Phone!, PrintAlign.Center);
        }

        document.Rule();

        if (model.IsVoided)
        {
            document
                .Rule('*')
                .Text("*** VOIDED ***", PrintAlign.Center, bold: true, scale: TextScale.Large)
                .Rule('*');
        }
        else if (model.IsReprint)
        {
            document.Text("-- REPRINT --", PrintAlign.Center, bold: true).Rule();
        }

        WriteHeader(document, model);

        document
            .Rule()
            .Cols($"Type: {model.OrderTypeLabel}", model.PrintedAtLocal.ToString("dd/MM/yy HH:mm"))
            .Cols("Served by", model.TakenBy)
            .Rule()
            .Text("ORDERED ITEMS", PrintAlign.Center, bold: true)
            .Rule();

        foreach (var entry in model.Entries)
        {
            WriteEntry(document, entry, language);
        }

        document
            .Rule()
            .Cols("Subtotal", PrintMoney.Amount(model.SubtotalPaisa));

        if (model.DiscountPaisa > 0)
        {
            document.Cols(model.DiscountLabel ?? "Discount", "-" + PrintMoney.Amount(model.DiscountPaisa));
        }

        if (model.ServiceChargePaisa > 0)
        {
            document.Cols(
                model.ServiceChargeLabel ?? "Service charge", PrintMoney.Amount(model.ServiceChargePaisa));
        }

        if (model.TaxPaisa > 0)
        {
            document.Cols(model.TaxLabel ?? "Tax", PrintMoney.Amount(model.TaxPaisa));
        }

        // Printed even at zero on the odd bill that lands exactly on a rupee, so the arithmetic
        // is always visibly complete in front of the customer.
        document.Cols("Rounding", "+" + PrintMoney.Amount(model.RoundingPaisa));

        document
            .Rule('=')
            .Cols("TOTAL", PrintMoney.Amount(model.TotalPaisa), bold: true, scale: TextScale.Tall)
            .Rule('=')
            .Space()
            .Text("Thank you", PrintAlign.Center)
            .Space()
            .Text(DeveloperCredit, PrintAlign.Center)
            .Text(DeveloperPhone, PrintAlign.Center)
            .Text(DeveloperSite, PrintAlign.Center);

        // Not a receipt yet. Said plainly at the foot, where the eye lands after the total,
        // because this slip is what a customer is handed to check before paying and it must not
        // double as proof of payment.
        if (model.IsProforma)
        {
            document
                .Space()
                .Rule()
                .Text("NOT A RECEIPT - BILL ONLY", PrintAlign.Center, bold: true)
                .Rule();
        }

        return document;
    }

    /// <summary>
    /// The bill number, the business date under it, and where the order is sitting under that —
    /// all centred, all stacked. The location sits a step below the number in size: it is the
    /// second thing looked for, not the first, and at full size a long area name would wrap.
    /// A take-away bill has no table at all, so one shape serves both order types rather than
    /// the header changing layout depending on which it is.
    /// </summary>
    private static void WriteHeader(PrintDocument document, BillPrintModel model)
    {
        document
            .Text($"Bill # {model.OrderNum}", PrintAlign.Center, bold: true, scale: TextScale.Large)
            .Text(model.BusinessDateLabel, PrintAlign.Center);

        var location = LocationLine(model);

        if (location is not null)
        {
            document.Text(location, PrintAlign.Center, bold: true, scale: TextScale.Wide);
        }
    }

    private static void WriteEntry(
        PrintDocument document, BillPrintEntry entry, PrintLanguageOptions language)
    {
        var name = NameResolver.Resolve(
            entry.Name, entry.NameUr, entry.VariantName, entry.VariantNameUr, language);

        // Thermal printers have no strikethrough, so a voided line is marked in words and
        // carries no amount. It stays on the paper because the customer watched it arrive.
        if (entry.IsVoided)
        {
            document.UrduRow(
                name.UrduText,
                name.English,
                latinSuffix: (name.LatinSuffix ?? "") + "  [VOID]");

            return;
        }

        // The name gets the full width to itself, and the money goes underneath it. On a 48
        // character roll that is the difference between a readable dish name and a truncated one.
        document.UrduRow(name.UrduText, name.English, latinSuffix: name.LatinSuffix);

        var secondary = NameResolver.Secondary(name, entry.NameUr, entry.VariantNameUr, language);

        if (secondary is not null)
        {
            document.UrduRow(
                name.UrduText is null ? secondary : null,
                name.UrduText is null ? entry.Name : secondary,
                indent: 2);
        }

        foreach (var component in entry.Components)
        {
            var componentName = NameResolver.Resolve(
                component.Name, component.NameUr, component.VariantName, component.VariantNameUr,
                language);

            document.UrduRow(
                componentName.UrduText,
                componentName.English,
                latinPrefix: $"{component.Quantity} x ",
                latinSuffix: componentName.LatinSuffix,
                indent: 6);
        }

        // What is charged for, which is not what the kitchen made if some were cancelled.
        var billable = entry.Quantity - entry.VoidedQuantity;

        document.Cols(
            $"{PrintMoney.Amount(entry.UnitPricePaisa)} x {billable}",
            PrintMoney.Amount(entry.LineTotalPaisa),
            indent: 2);

        // Said out loud rather than left to the arithmetic. A customer who cancelled one of five
        // rotis should be able to see that on the paper instead of having to trust the total.
        if (entry.VoidedQuantity > 0)
        {
            document.Cols($"({entry.VoidedQuantity} cancelled)", "", indent: 2);
        }
    }

    /// <summary>Null for take-away, which has no table and no area to name.</summary>
    internal static string? LocationLine(BillPrintModel model)
    {
        if (model.TableLabel is { Length: > 0 })
        {
            return model.AreaName is { Length: > 0 }
                ? $"{model.AreaName} - {model.TableLabel}"
                : model.TableLabel;
        }

        return model.AreaName is { Length: > 0 } ? model.AreaName : null;
    }
}
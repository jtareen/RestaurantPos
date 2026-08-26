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

public static class KotDocumentBuilder
{
    public static PrintDocument Build(KotPrintModel model, PrintLanguageOptions language)
    {
        var description = model.IsCancellation
            ? $"Cancellation KOT #{model.OrderNum}"
            : $"KOT #{model.OrderNum} batch {model.BatchNo}";

        var slug = model.IsCancellation
            ? $"kot-{model.OrderNum}-cancel"
            : $"kot-{model.OrderNum}-b{model.BatchNo}";

        var document = new PrintDocument(PrintRole.Kot, description, slug);

        if (model.IsCancellation)
        {
            document
                .Rule('*')
                .Text("*** CANCELLED ***", PrintAlign.Center, bold: true, scale: TextScale.Large)
                .Rule('*');
        }
        else if (model.IsReprint)
        {
            document.Text("-- REPRINT --", PrintAlign.Center, bold: true);
        }

        // Where to take it, in the largest type on the slip. The cook reads this from across the
        // pass and never needs the rest.
        document
            .Text(LocationLine(model), PrintAlign.Center, bold: true, scale: TextScale.Large)
            .Cols($"Order #{model.OrderNum}", $"Batch {model.BatchNo}", bold: true)
            .Cols(model.TakenBy, model.PrintedAtLocal.ToString("HH:mm"))
            .Rule();

        foreach (var line in model.Lines)
        {
            if (!string.IsNullOrWhiteSpace(line.DealName))
            {
                document.Text(line.DealName!, bold: true);
            }

            var indent = string.IsNullOrWhiteSpace(line.DealName) ? 0 : 2;

            // Quantity leads rather than trails. A kitchen ticket is read for counts first, and
            // a trailing "x2" is the thing that gets missed at speed.
            var quantity = $"x{line.Quantity}";
            var english = Compose(line.Name, line.VariantName);
            var urdu = Compose(line.NameUr, line.VariantName);

            if (language.UrduFirst && urdu is not null)
            {
                document.UrduCols(urdu, quantity, bold: true, scaleFactor: 1.25f);

                if (language.ShowSecondary)
                {
                    document.Cols(english!, "", indent: indent + 2);
                }
            }
            else
            {
                document.Cols(english!, quantity, bold: true, scale: TextScale.Tall, indent: indent);

                // Even on an English-led ticket the Urdu name is worth printing — the cook is
                // the one reading it.
                if (language.ShowSecondary)
                {
                    document.Urdu(urdu);
                }
            }

            if (!string.IsNullOrWhiteSpace(line.Notes))
            {
                document.Text($"   >> {line.Notes}", bold: true);
            }
        }

        document.Rule();

        if (!string.IsNullOrWhiteSpace(model.OrderNotes))
        {
            document.Text($"Order note: {model.OrderNotes}", bold: true).Rule();
        }

        return document;
    }

    private static string LocationLine(KotPrintModel model)
    {
        if (model.TableLabel is { Length: > 0 }) return model.TableLabel;
        if (model.AreaName is { Length: > 0 }) return model.AreaName;

        return model.OrderTypeLabel;
    }

    /// <summary>Null when there is no name in that language — the caller falls back.</summary>
    private static string? Compose(string? name, string? variantName) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : string.IsNullOrWhiteSpace(variantName) ? name : $"{name} ({variantName})";
}

public static class BillDocumentBuilder
{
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

        // Not a receipt yet. Said plainly, because this slip is what a customer is handed to
        // check before paying and it must not double as proof of payment.
        if (model.IsProforma)
        {
            document.Text("NOT A RECEIPT - BILL ONLY", PrintAlign.Center, bold: true).Rule();
        }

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

        document
            .Cols($"Bill #{model.OrderNum}", model.BusinessDateLabel, bold: true)
            .Cols(LocationLine(model), model.PrintedAtLocal.ToString("dd/MM/yy HH:mm"))
            .Cols("Served by", model.TakenBy)
            .Rule()
            .Cols("Item", "Amount", bold: true)
            .Rule();

        foreach (var line in model.Lines)
        {
            WriteLine(document, line, language);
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

        return document
            .Rule('=')
            .Cols("TOTAL", PrintMoney.Amount(model.TotalPaisa), bold: true, scale: TextScale.Tall)
            .Rule('=')
            .Space()
            .Text("Thank you", PrintAlign.Center);
    }

    private static void WriteLine(PrintDocument document, BillPrintLine line, PrintLanguageOptions language)
    {
        var english = Compose(line.Name, line.VariantName)!;
        var urdu = Compose(line.NameUr, line.VariantName);
        var indent = line.IsDealComponent ? 2 : 0;

        // Thermal printers have no strikethrough, so a voided line is marked in words and
        // carries no amount. It stays on the paper because the customer watched it arrive.
        if (line.IsVoided)
        {
            document.Cols($"{line.Quantity} x {english}  [VOID]", "", indent: indent);
            return;
        }

        // Deal components are zero-priced by design — the bundle price sits on the header.
        var amount = line.IsDealComponent ? "" : PrintMoney.Amount(line.LineTotalPaisa);

        // What is charged for, which is not what the kitchen made if some were cancelled.
        var billable = line.Quantity - line.VoidedQuantity;

        if (language.UrduFirst && urdu is not null)
        {
            // The quantity rides with the amount on the Latin side, so nothing numeric has to
            // survive a bidi run inside the shaped Urdu text.
            var value = line.IsDealComponent ? $"{billable} x" : $"{billable} x {amount}";

            document.UrduCols(urdu, value);

            if (language.ShowSecondary)
            {
                document.Cols(english, "", indent: indent + 2);
            }
        }
        else
        {
            document.Cols($"{billable} x {english}", amount, indent: indent);

            if (language.ShowSecondary)
            {
                document.Urdu(urdu);
            }
        }

        // Said out loud rather than left to the arithmetic. A customer who cancelled one of five
        // rotis should be able to see that on the paper instead of having to trust the total.
        if (line.VoidedQuantity > 0)
        {
            document.Cols($"({line.VoidedQuantity} cancelled)", "", indent: indent + 2);
        }
    }

    private static string LocationLine(BillPrintModel model)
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

    private static string? Compose(string? name, string? variantName) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : string.IsNullOrWhiteSpace(variantName) ? name : $"{name} ({variantName})";
}
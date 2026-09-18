using System.Globalization;
using System.Text;
using Microsoft.JSInterop;

namespace RestaurantPos.Web.Services.Reports;

/// <summary>
/// Builds and hands over a CSV.
///
/// CSV rather than PDF, deliberately. The reports that leave this machine go to an accountant or
/// into a spreadsheet, and both want columns they can sort — not a page they can only look at. It
/// also costs no dependency, which a PDF library would.
/// </summary>
public static class CsvFile
{
    /// <summary>
    /// Quotes a field only when it needs it, and doubles any quote inside.
    ///
    /// Also quotes anything that starts with <c>=</c>, <c>+</c>, <c>-</c> or <c>@</c>: Excel
    /// treats those as formulas, and an ingredient called "-Chilli" should not become a
    /// calculation.
    /// </summary>
    private static string Field(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";

        var risky = value.IndexOfAny([',', '"', '\n', '\r']) >= 0
                    || value[0] is '=' or '+' or '-' or '@'
                    || value != value.Trim();

        return risky ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }

    public static string Build(
        IEnumerable<string> headers, IEnumerable<IEnumerable<string?>> rows)
    {
        var builder = new StringBuilder();

        builder.AppendLine(string.Join(',', headers.Select(Field)));

        foreach (var row in rows)
        {
            builder.AppendLine(string.Join(',', row.Select(Field)));
        }

        return builder.ToString();
    }

    /// <summary>Money as a plain number, so the spreadsheet can total the column.</summary>
    public static string Rupees(int paisa) =>
        (paisa / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    public static string Number(decimal value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// Sends the file to the browser.
    ///
    /// Written with a UTF-8 BOM: without it Excel opens Urdu item names as mojibake, which is the
    /// first thing anyone would notice and the last thing they would diagnose.
    /// </summary>
    public static async ValueTask DownloadAsync(
        IJSRuntime js, string fileName, string content, CancellationToken ct = default)
    {
        var bytes = Encoding.UTF8.GetPreamble()
            .Concat(Encoding.UTF8.GetBytes(content))
            .ToArray();

        await js.InvokeVoidAsync(
            "downloadFile", ct, fileName, "text/csv;charset=utf-8", Convert.ToBase64String(bytes));
    }
}
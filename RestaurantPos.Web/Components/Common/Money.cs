using System.Globalization;

namespace RestaurantPos.Web.Components.Common;

/// <summary>
/// Paisa in, text out — and back again. Money is an integer everywhere in the app; rupees
/// exist only at the UI boundary, which is exactly here.
/// </summary>
public static class Money
{
    /// <summary>"Rs 250" for whole rupees, "Rs 249.50" when there are paisa.</summary>
    public static string Format(int paisa)
    {
        var rupees = paisa / 100m;

        return paisa % 100 == 0
            ? $"Rs {rupees.ToString("N0", CultureInfo.InvariantCulture)}"
            : $"Rs {rupees.ToString("N2", CultureInfo.InvariantCulture)}";
    }

    /// <summary>Collapses to a single price when both ends match.</summary>
    public static string FormatRange(int minPaisa, int maxPaisa) =>
        minPaisa == maxPaisa ? Format(minPaisa) : $"{Format(minPaisa)} – {Format(maxPaisa)}";

    /// <summary>
    /// Parses what a person types into a price box: "250", "250.5", "1,250.00", "Rs 250".
    /// Rejects anything with more than two decimal places rather than silently rounding
    /// someone's 250.567 into 250.57.
    /// </summary>
    public static bool TryParseRupees(string? input, out int paisa)
    {
        paisa = 0;

        if (string.IsNullOrWhiteSpace(input)) return false;

        var cleaned = input.Trim()
            .Replace("Rs", "", StringComparison.OrdinalIgnoreCase)
            .Replace(",", "")
            .Trim();

        if (!decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var rupees))
        {
            return false;
        }

        if (rupees < 0) return false;

        var scaled = rupees * 100m;

        if (scaled != decimal.Truncate(scaled)) return false;
        if (scaled > int.MaxValue) return false;

        paisa = (int)scaled;
        return true;
    }

    /// <summary>Fills a price box for editing: no currency symbol, no thousands separator.</summary>
    public static string ToEditString(int paisa)
    {
        var rupees = paisa / 100m;

        return paisa % 100 == 0
            ? rupees.ToString("0", CultureInfo.InvariantCulture)
            : rupees.ToString("0.00", CultureInfo.InvariantCulture);
    }
}
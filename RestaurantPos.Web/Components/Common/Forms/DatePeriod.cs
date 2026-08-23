using System.Globalization;

namespace RestaurantPos.Web.Components.Common;

/// <summary>
/// A closed date range, either end optional. Both null means no filter at all.
///
/// A value type rather than two loose <c>DateOnly?</c> fields on every page, because the two
/// ends are one decision: a page that holds them separately can render a half-applied range,
/// and every caller ends up writing the same "is either one set" check.
///
/// Named DatePeriod rather than the obvious DateRange because MudBlazor already has a
/// <c>DateRange</c>, and both namespaces are in _Imports — every use of the name would be an
/// ambiguous reference. A global using alias would fix the symptom while quietly shadowing
/// MudBlazor's type for anyone who later wants it.
/// </summary>
public readonly record struct DatePeriod(DateOnly? From, DateOnly? To)
{
    public static DatePeriod None => default;

    public bool HasValue => From is not null || To is not null;

    /// <summary>One day, both ends the same.</summary>
    public static DatePeriod Day(DateOnly day) => new(day, day);

    /// <summary>Monday to Sunday around the given day. Weeks here start on Monday.</summary>
    public static DatePeriod Week(DateOnly day)
    {
        var monday = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
        return new DatePeriod(monday, monday.AddDays(6));
    }

    public static DatePeriod Month(int year, int month)
    {
        var first = new DateOnly(year, month, 1);
        return new DatePeriod(first, first.AddMonths(1).AddDays(-1));
    }

    public static DatePeriod Year(int year) =>
        new(new DateOnly(year, 1, 1), new DateOnly(year, 12, 31));

    /// <summary>
    /// What the trigger button shows. Collapses to the shortest true description — a whole
    /// month reads as "August 2026", not as "1 Aug 2026 – 31 Aug 2026", which is the same fact
    /// spelled out twice as long.
    /// </summary>
    public string? Label
    {
        get
        {
            if (From is null && To is null) return null;
            if (From is null) return $"Until {Format(To!.Value)}";
            if (To is null) return $"From {Format(From.Value)}";

            var from = From.Value;
            var to = To.Value;

            if (from == to) return Format(from);

            if (from.Day == 1 && to == from.AddMonths(1).AddDays(-1))
            {
                return from.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
            }

            if (from is { Month: 1, Day: 1 } && to is { Month: 12, Day: 31 } && from.Year == to.Year)
            {
                return from.Year.ToString(CultureInfo.InvariantCulture);
            }

            // Same month, and later the same year: no need to repeat either.
            if (from.Year == to.Year && from.Month == to.Month)
            {
                return $"{from.Day}–{Format(to)}";
            }

            return from.Year == to.Year
                ? $"{from.ToString("d MMM", CultureInfo.InvariantCulture)} – {Format(to)}"
                : $"{Format(from)} – {Format(to)}";
        }
    }

    private static string Format(DateOnly date) =>
        date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
}
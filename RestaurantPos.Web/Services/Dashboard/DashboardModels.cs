using RestaurantPos.Web.Components.Common;

namespace RestaurantPos.Web.Services.Dashboard;

/// <summary>How loudly something on the attention list is asking to be dealt with.</summary>
public enum AttentionLevel
{
    /// <summary>Worth knowing. Nothing breaks if it is left until tomorrow.</summary>
    Info,

    /// <summary>Costs money or goodwill if ignored this week.</summary>
    Warning,

    /// <summary>Already going wrong. Stock at zero mid-service, a bill past its due date.</summary>
    Critical
}

/// <summary>Which way the takings are drawn.</summary>
public enum TrendStyle
{
    /// <summary>Each period as its own quantity. Better for comparing one against another.</summary>
    Bar,

    /// <summary>Periods as a continuous run. Better for seeing the direction of travel.</summary>
    Line
}

/// <summary>What one point on the trend covers.</summary>
public enum TrendBucket
{
    Day,
    Week,
    Month
}

/// <summary>The ranges the dashboard offers without opening a calendar.</summary>
public enum RangePreset
{
    Today,
    Yesterday,
    ThisWeek,
    ThisMonth,
    LastMonth,
    Custom
}

/// <summary>
/// Turns presets into date ranges and back, and works out what "the period before this one" means.
///
/// Everything here is anchored on the <em>business date</em>, never on <c>DateTime.Today</c>. A
/// session opened at 2pm and closed at 3am belongs to the day it opened, so at 1am those two
/// disagree — which is exactly when a restaurant owner looks at a dashboard.
/// </summary>
public static class Ranges
{
    public static DatePeriod For(RangePreset preset, DateOnly businessDate) => preset switch
    {
        RangePreset.Today => DatePeriod.Day(businessDate),
        RangePreset.Yesterday => DatePeriod.Day(businessDate.AddDays(-1)),
        RangePreset.ThisWeek => DatePeriod.Week(businessDate),
        RangePreset.ThisMonth => DatePeriod.Month(businessDate.Year, businessDate.Month),
        RangePreset.LastMonth => Previous(DatePeriod.Month(businessDate.Year, businessDate.Month)),
        _ => DatePeriod.Day(businessDate)
    };

    /// <summary>Which chip to light up. Custom when the range matches none of them.</summary>
    public static RangePreset Detect(DatePeriod period, DateOnly businessDate)
    {
        foreach (var preset in new[]
        {
            RangePreset.Today, RangePreset.Yesterday,
            RangePreset.ThisWeek, RangePreset.ThisMonth, RangePreset.LastMonth
        })
        {
            if (For(preset, businessDate) == period) return preset;
        }

        return RangePreset.Custom;
    }

    /// <summary>
    /// The same length of time, immediately before.
    ///
    /// A whole calendar month steps back a calendar month rather than 31 days: comparing March
    /// against "the 31 days before March" would put most of February and the tail of January
    /// against it, and nobody reads a month-on-month figure that way.
    /// </summary>
    public static DatePeriod Previous(DatePeriod period)
    {
        if (period.From is not { } from || period.To is not { } to) return DatePeriod.None;

        if (IsWholeMonth(from, to))
        {
            var previousMonth = from.AddMonths(-1);

            return DatePeriod.Month(previousMonth.Year, previousMonth.Month);
        }

        var length = to.DayNumber - from.DayNumber + 1;

        return new DatePeriod(from.AddDays(-length), to.AddDays(-length));
    }

    /// <summary>What the comparison note calls the previous period.</summary>
    public static string PreviousLabel(DatePeriod period)
    {
        if (period.From is not { } from || period.To is not { } to) return "the period before";

        if (IsWholeMonth(from, to)) return "the month before";

        var length = to.DayNumber - from.DayNumber + 1;

        return length switch
        {
            1 => "the day before",
            7 => "the week before",
            _ => $"the previous {length} days"
        };
    }

    private static bool IsWholeMonth(DateOnly from, DateOnly to) =>
        from.Day == 1 && to == from.AddMonths(1).AddDays(-1);

    /// <summary>The most bars worth drawing before they stop being individually readable.</summary>
    private const int MaxPoints = 45;

    /// <summary>
    /// How much time one point on the trend should cover.
    ///
    /// Decided by how many bars each option would actually produce, not by the calendar span of
    /// the range. Those are different numbers whenever a restaurant is shut some days, or when
    /// the range reaches past the data at either end — two months of a place trading four days a
    /// week is thirty-odd bars, which reads perfectly well, while the span alone would say
    /// "weekly" and collapse it into six.
    ///
    /// Finest first, so the chart only coarsens when it has to.
    /// </summary>
    public static TrendBucket BucketFor(IEnumerable<DateOnly> tradingDays)
    {
        var dates = tradingDays as IReadOnlyCollection<DateOnly> ?? tradingDays.ToList();

        if (dates.Count <= MaxPoints) return TrendBucket.Day;

        var weeks = dates
            .Select(d => d.AddDays(-(((int)d.DayOfWeek + 6) % 7)))
            .Distinct()
            .Count();

        return weeks <= MaxPoints ? TrendBucket.Week : TrendBucket.Month;
    }
}

/// <summary>
/// One wedge of a share chart, already labelled and formatted.
///
/// The service formats the value rather than the component, because only the service knows
/// whether a number is money, a count of orders or a quantity of food.
/// </summary>
public sealed record Slice(string Label, int Value, string ValueText)
{
    /// <summary>
    /// True for the rolled-up remainder. The component greys it, because "everyone else" is
    /// context for the named wedges rather than a competitor to them.
    /// </summary>
    public bool IsOther { get; init; }
}

/// <summary>
/// Turns a long tail into a readable chart.
///
/// A pie with eleven wedges answers nothing — the eye cannot rank slivers. Rolling the tail into
/// one "Other" keeps the leaders comparable and still lets the total add up.
/// </summary>
public static class Shares
{
    /// <summary>
    /// Top <paramref name="top"/> by value, with the remainder combined.
    ///
    /// Nothing is rolled up when the tail is a single entry: an "Other" wedge standing for one
    /// waiter is strictly worse than naming them, so the cut only happens when it earns its place.
    /// </summary>
    public static IReadOnlyList<Slice> TopWithOther(
        IEnumerable<(string Label, int Value)> all,
        int top,
        Func<int, string> format,
        string otherLabel = "Everyone else")
    {
        var ordered = all
            .Where(x => x.Value > 0)
            .OrderByDescending(x => x.Value)
            .ToList();

        if (ordered.Count == 0) return [];

        if (ordered.Count <= top + 1)
        {
            return ordered
                .Select(x => new Slice(x.Label, x.Value, format(x.Value)))
                .ToList();
        }

        var slices = ordered
            .Take(top)
            .Select(x => new Slice(x.Label, x.Value, format(x.Value)))
            .ToList();

        var rest = ordered.Skip(top).Sum(x => x.Value);

        slices.Add(new Slice(otherLabel, rest, format(rest)) { IsOther = true });

        return slices;
    }
}

/// <summary>One line on the "needs attention" list.</summary>
public sealed record AttentionItem(
    AttentionLevel Level,
    string Icon,
    string Title,
    string Detail,
    string Href);

/// <summary>
/// One point on the trend.
///
/// Carries its own labels rather than deriving them from the date, because a point can stand for
/// a day, a week or a month and only the query that built it knows which.
/// </summary>
public sealed record SalesBar(
    DateOnly Date, string Label, string ShortLabel, int NetPaisa, int OrderCount, int CostPaisa)
{
    public string NetText => Money.Format(NetPaisa);

    public string CostText => Money.Format(CostPaisa);

    /// <summary>
    /// False for every sale taken before cost stamping was switched on. Those rows genuinely have
    /// no cost recorded, and drawing them as zero would show a 100% margin that never happened.
    /// </summary>
    public bool CostTracked => CostPaisa > 0;

    /// <summary>Takings less the cost of the food. Not profit — rent and wages are not in it.</summary>
    public int GrossPaisa => NetPaisa - CostPaisa;

    public int? MarginPercent => NetPaisa <= 0 || !CostTracked
        ? null
        : (int)Math.Round(GrossPaisa * 100d / NetPaisa);
}

/// <summary>How many live orders are sitting in one workflow stage.</summary>
public sealed record StageCount(int? StageId, string Name, int Count);

/// <summary>
/// The live board, condensed to what fits on a dashboard: where orders are sitting and whether
/// anything has been sitting too long.
///
/// Never filtered by the page's date range. This is a position, not a flow — "what was open
/// between the 1st and the 15th" is not a question anyone asks.
/// </summary>
public sealed record LiveService(
    int PendingCount,
    int InProgressCount,
    IReadOnlyList<StageCount> Stages,
    int? OldestMinutes,
    string? OldestLabel,
    int TablesOccupied,
    int TablesActive)
{
    public int LiveCount => PendingCount + InProgressCount;

    public bool IsQuiet => LiveCount == 0;

    /// <summary>
    /// Twenty-five minutes in one stage is the point where a dine-in table starts noticing.
    /// A threshold rather than a colour scale, because the only useful question here is
    /// "should I walk over there".
    /// </summary>
    public bool HasStaleOrder => OldestMinutes is >= 25;

    public string OldestText => OldestMinutes is null
        ? "—"
        : OldestMinutes < 60
            ? $"{OldestMinutes} min"
            : $"{OldestMinutes / 60}h {OldestMinutes % 60}m";
}

/// <summary>A dish or deal, by what it earned over the selected range.</summary>
public sealed record TopSeller(string Name, int Quantity, int RevenuePaisa)
{
    public string RevenueText => Money.Format(RevenuePaisa);
}

/// <summary>
/// What the restaurant owes, and what it spent.
///
/// The two halves answer to different clocks and that is deliberate. Spend is a flow and follows
/// the page's date range; payables, overdue bills and unpaid expenses are positions as they stand
/// right now, because "what did I owe last March" is a question for an accountant, not a till.
/// </summary>
public sealed record MoneyOut(
    int PayablesPaisa,
    int SupplierCount,
    int OverdueCount,
    int OverduePaisa,
    int UnpaidExpenseCount,
    int UnpaidExpensePaisa,
    int PurchasesInRangePaisa,
    int ExpensesInRangePaisa,
    int SupplierCashOutPaisa,
    int ExpensesPaidInRangePaisa,
    int FoodCostInRangePaisa,
    DateOnly? CostTrackedFrom)
{
    public static MoneyOut Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);

    public string PayablesText => Money.Format(PayablesPaisa);

    public string OverdueText => Money.Format(OverduePaisa);

    /// <summary>
    /// What the period took on: bills received plus expenses entered, whether or not the money
    /// has left yet. This is the figure that lines up with the rest of the app's reporting.
    /// </summary>
    public int CommittedPaisa => PurchasesInRangePaisa + ExpensesInRangePaisa;

    /// <summary>
    /// What actually left the till: payments made to suppliers plus expenses marked paid. On
    /// credit terms this is a different number from Committed, and the gap is the point.
    /// </summary>
    public int CashOutPaisa => SupplierCashOutPaisa + ExpensesPaidInRangePaisa;

    public string CommittedText => Money.Format(CommittedPaisa);

    public string CashOutText => Money.Format(CashOutPaisa);

    public string FoodCostText => Money.Format(FoodCostInRangePaisa);

    /// <summary>Null until cost stamping has been running long enough to cover the range.</summary>
    public bool HasFoodCost => FoodCostInRangePaisa > 0;
}
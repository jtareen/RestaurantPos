namespace RestaurantPos.Web.Services.Common;

/// <summary>
/// What every list query returns: the page of rows, plus the total row
/// count so the pager knows how many pages exist.
/// </summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total)
{
    public static PagedResult<T> Empty { get; } =
        new(Array.Empty<T>(), 0);
}
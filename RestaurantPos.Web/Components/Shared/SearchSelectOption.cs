namespace RestaurantPos.Web.Components.Shared;

/// <summary>
/// One choosable row in <c>SearchSelect</c>. Callers map their own read models onto this, so the
/// control stays ignorant of menus, tables, or anything else it will end up listing.
/// </summary>
/// <param name="Value">What comes back when this row is chosen.</param>
/// <param name="Label">The main line, and what the input shows once chosen.</param>
/// <param name="Detail">
/// Optional second line — a category, a price, a code. Searched along with the label.
/// </param>
public sealed record SearchSelectOption<TValue>(TValue Value, string Label, string? Detail = null);
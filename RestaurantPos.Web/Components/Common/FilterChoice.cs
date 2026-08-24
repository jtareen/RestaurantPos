namespace RestaurantPos.Web.Components.Common;

/// <summary>
/// One option in a <c>FilterSelect</c>. Pages map their own read models onto this, so the
/// control stays ignorant of waiters, areas, categories or anything else it will end up listing.
///
/// The value is a string on purpose. Every filter in the app closes over the same type that way,
/// which is what lets one component serve an int id, a user id and an enum without three
/// generic instantiations — the page parses it back on the way out.
/// </summary>
/// <param name="Value">Empty means no filter. Never a sentinel like "0" or "all".</param>
public sealed record FilterChoice(string Value, string Label);
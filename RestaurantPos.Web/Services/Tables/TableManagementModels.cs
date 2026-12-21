using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Tables;

/// <summary>
/// Read models for the table management screen. Projections, not entities: the page never
/// holds a tracked row from a disposed context.
/// </summary>
public sealed record AreaRow(
    int Id,
    string Name,
    string Prefix,
    bool IsActive,
    int SortOrder,
    int TableCount,
    int WaiterCount);

public sealed record TableRow(
    int Id,
    int AreaId,
    string AreaPrefix,
    string Name,
    bool IsActive,
    int SortOrder,
    bool HasLiveOrder,
    int WaiterCount)
{
    /// <summary>Composed at render time, never stored. "G" + "1" => "G1".</summary>
    public string Code => AreaPrefix + Name;
}

public sealed record WaiterOption(string Id, string Name, string Code, bool IsActive);

/// <summary>Bulk table creation reports what it skipped, so the page can say so.</summary>
public sealed record BulkCreateOutcome(OperationResult Result, int Created, int Skipped);
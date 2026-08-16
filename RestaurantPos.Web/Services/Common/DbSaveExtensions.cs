using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace RestaurantPos.Web.Services.Common;

/// <summary>
/// Turns a unique-violation into a message on the field that caused it.
///
/// Every admin service pre-checks uniqueness before saving, but two devices in the same second
/// will still race past that check. This is the second line: map the constraint name the
/// database reports back onto the same error code the pre-check would have produced, so the
/// user sees one behaviour either way.
/// </summary>
public static class DbSaveExtensions
{
    public static async Task<OperationResult> SaveMappedAsync(
        this DbContext db,
        ILogger logger,
        IReadOnlyDictionary<string, OperationError> constraintMap,
        CancellationToken ct = default)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return OperationResult.Success;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" } pg)
        {
            logger.LogWarning(ex, "Unique violation on {Constraint}", pg.ConstraintName);

            return pg.ConstraintName is not null && constraintMap.TryGetValue(pg.ConstraintName, out var mapped)
                ? OperationResult.Fail(mapped.Code, mapped.Description)
                : OperationResult.Fail("Conflict", "Someone else changed this first. Refresh and try again.");
        }
    }
}
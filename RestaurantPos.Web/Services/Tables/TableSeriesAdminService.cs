using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Tables;

/// <summary>
/// Table series for restaurants that don't use areas. A series is the letter in front of a table
/// code (A1, B4), and the schema keeps that letter on the area, so each series is an area behind
/// the scenes. This finds or makes the area for a series, so the table screens never have to
/// mention areas. Every write still goes through <see cref="AreaAdminService"/> and
/// <see cref="TableAdminService"/>, so their gates apply unchanged.
/// </summary>
public sealed class TableSeriesAdminService(
    IDbContextFactory<AppDbContext> factory,
    AreaAdminService areas,
    TableAdminService tables,
    CurrentUser currentUser)
{
    /// <summary>Same limit as the area prefix the series is stored as.</summary>
    public const int MaxSeriesLength = 5;

    /// <summary>ck_area_prefix_format wants uppercase with no whitespace.</summary>
    public static string Normalise(string? series) => (series ?? "").Trim().ToUpperInvariant();

    /// <summary>
    /// The area a new table in this series goes into. A hidden series is brought back without
    /// its old tables, because hiding never recorded which of them were already hidden.
    /// </summary>
    public async Task<(OperationResult Result, int? AreaId)> ResolveAsync(
        string series, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return (guard, null);

        var prefix = Normalise(series);

        var invalid = Validate(prefix);
        if (invalid is not null) return (invalid, null);

        var existing = await FindAsync(prefix, ct);

        if (existing is { IsActive: true }) return (OperationResult.Success, existing.Id);

        if (existing is not null)
        {
            var restored = await areas.ActivateAsync(existing.Id, restoreTables: false, ct);

            return restored.Succeeded
                ? (OperationResult.Success, existing.Id)
                : (SeriesFailed(prefix), null);
        }

        // The outcome is not trusted on its own: on a failed create another device may have
        // started the same series in the same second, and that one is just as good. So the
        // area is read back either way.
        await areas.CreateAsync($"{prefix} series", prefix, ct);

        var made = await FindAsync(prefix, ct);

        return made is { IsActive: true }
            ? (OperationResult.Success, made.Id)
            : (SeriesFailed(prefix), null);
    }

    /// <summary>
    /// Restores a hidden table, bringing its series back first if that was hidden too. Without
    /// this the owner would be told to restore an area they cannot see.
    /// </summary>
    public async Task<OperationResult> RestoreTableAsync(int tableId, CancellationToken ct = default)
    {
        var guard = await RequireOwnerAsync();
        if (!guard.Succeeded) return guard;

        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            var area = await db.Set<DiningTable>().AsNoTracking()
                .Where(t => t.Id == tableId)
                .Select(t => new { t.AreaId, t.Area.IsActive })
                .FirstOrDefaultAsync(ct);

            if (area is { IsActive: false })
            {
                var restored = await areas.ActivateAsync(area.AreaId, restoreTables: false, ct);
                if (!restored.Succeeded) return restored;
            }
        }

        return await tables.ActivateAsync(tableId, ct);
    }

    private static OperationResult? Validate(string prefix)
    {
        if (prefix.Length == 0)
        {
            return OperationResult.Fail("SeriesRequired", "Enter a series.");
        }

        if (prefix.Length > MaxSeriesLength)
        {
            return OperationResult.Fail(
                "InvalidSeries", $"Series must be {MaxSeriesLength} characters or fewer.");
        }

        if (!prefix.All(char.IsLetterOrDigit))
        {
            return OperationResult.Fail(
                "InvalidSeries", "Series takes letters and numbers only, with no spaces.");
        }

        return null;
    }

    private async Task<SeriesArea?> FindAsync(string prefix, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<Area>().AsNoTracking()
            .Where(a => a.Prefix == prefix)
            .Select(a => new SeriesArea(a.Id, a.IsActive))
            .FirstOrDefaultAsync(ct);
    }

    private static OperationResult SeriesFailed(string prefix) =>
        OperationResult.Fail("InvalidSeries", $"Couldn't start series {prefix}. Try again, or use another series.");

    private async Task<OperationResult> RequireOwnerAsync()
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        return userId is null || !isOwner
            ? OperationResult.Fail("Forbidden", "Only the owner can change the tables.")
            : OperationResult.Success;
    }

    private sealed record SeriesArea(int Id, bool IsActive);
}

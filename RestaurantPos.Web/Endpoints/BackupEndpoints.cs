using RestaurantPos.Data.Identity;
using RestaurantPos.Web.Services.Backup;

namespace RestaurantPos.Web.Endpoints;

/// <summary>
/// Streaming a file out of a Blazor Server circuit means holding it in the server's memory for
/// the length of the download, and these artifacts are as large as the restaurant's photo folder.
/// A plain endpoint streams straight off disk instead.
/// </summary>
public static class BackupEndpoints
{
    public static IEndpointRouteBuilder MapBackupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/settings/backup/download/{name}", async (
            string name,
            BackupService backups,
            BackupStoreFactory stores,
            CancellationToken ct) =>
        {
            // The name arrives from a URL. Rejected outright rather than sanitised.
            if (!BackupNames.IsSafe(name)) return Results.BadRequest();

            var destination = await backups.FindHolderAsync(name, ct);

            // Also the answer for a backup that has since been pruned, which is the common case
            // for an old row in the history table.
            if (destination is null) return Results.NotFound();

            var stream = await stores.Create(destination).OpenAsync(name, ct);

            return Results.File(stream, "application/octet-stream", name);
        })
        .RequireAuthorization(policy => policy.RequireRole(Roles.Owner));

        return endpoints;
    }
}
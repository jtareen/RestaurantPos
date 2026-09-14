using System.Text.RegularExpressions;

namespace RestaurantPos.Web.Services.Backup;

/// <summary>
/// Artifact names. One place, because the name is both a display string and part of a path that
/// arrives from a query string on the download endpoint.
/// </summary>
public static partial class BackupNames
{
    /// <summary>restaurantpos_mydb_20260914-030012.rpbak</summary>
    public static string Build(string databaseName, DateTime createdAtUtc, string extension)
    {
        var slug = Slug(databaseName);
        var stamp = createdAtUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss");

        return $"restaurantpos_{slug}_{stamp}{extension}";
    }

    /// <summary>
    /// A name is only ever a file in a known folder. Anything carrying a separator, a drive or a
    /// parent segment is rejected outright rather than sanitised — sanitising invites the next
    /// encoding trick, rejecting does not.
    /// </summary>
    public static bool IsSafe(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.Length <= 200
        && SafeName().IsMatch(name);

    public static string EnsureSafe(string name) =>
        IsSafe(name) ? name : throw new ArgumentException($"Unsafe backup name: {name}", nameof(name));

    private static string Slug(string value)
    {
        var slug = NonSlug().Replace(value.ToLowerInvariant(), "-").Trim('-');

        return slug.Length > 0 ? slug[..Math.Min(slug.Length, 40)] : "db";
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonSlug();
}
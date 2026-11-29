using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Menu;

/// <summary>
/// The rules for POS codes, stated once and shared by the variant, item and deal services the
/// way RecipeAdminService.PrepareAsync is shared.
///
/// Sizes and deals draw from one namespace: typing B12 must mean exactly one thing on the POS.
/// Each table's unique index catches a race within that table; the check across the two tables
/// lives only here, because a single index cannot span both.
/// </summary>
public static partial class MenuCodeRules
{
    public const int MaxLength = 8;

    /// <summary>Upper-case and trimmed, or null for blank. "b12" and "B12" are the same code.</summary>
    public static string? Normalize(string? code) =>
        string.IsNullOrWhiteSpace(code) ? null : code.Trim().ToUpperInvariant();

    /// <summary>Checks an already-normalised code. Null is always valid: codes are optional.</summary>
    public static OperationResult? Validate(string? code)
    {
        if (code is null) return null;

        return CodePattern().IsMatch(code)
            ? null
            : OperationResult.Fail("InvalidCode", $"Letters and numbers only, up to {MaxLength}.");
    }

    /// <summary>
    /// Who already holds this code, if anyone. Names the holder, because "B12 is taken" leaves
    /// the owner hunting through the menu for it.
    /// </summary>
    public static async Task<OperationResult?> FindClashAsync(
        AppDbContext db, string? code, int? excludeVariantId, int? excludeDealId, CancellationToken ct)
    {
        if (code is null) return null;

        var variant = await db.Set<MenuItemVariant>().AsNoTracking()
            .Where(v => v.Code == code && (excludeVariantId == null || v.Id != excludeVariantId))
            .Select(v => new { Item = v.MenuItem.NameEng, Size = v.NameEng })
            .FirstOrDefaultAsync(ct);

        if (variant is not null)
        {
            return Duplicate(code, $"{variant.Item} · {variant.Size}");
        }

        var deal = await db.Set<Deal>().AsNoTracking()
            .Where(d => d.Code == code && (excludeDealId == null || d.Id != excludeDealId))
            .Select(d => d.NameEng)
            .FirstOrDefaultAsync(ct);

        return deal is null ? null : Duplicate(code, $"the deal {deal}");
    }

    /// <summary>For the constraint maps: what a racing unique violation on either index reads as.</summary>
    public static OperationError DuplicateError =>
        new("DuplicateCode", "That code is already used. Pick another.");

    private static OperationResult Duplicate(string code, string holder) =>
        OperationResult.Fail("DuplicateCode", $"{code} is already used by {holder}.");

    [GeneratedRegex("^[A-Z0-9]{1,8}$")]
    private static partial Regex CodePattern();
}

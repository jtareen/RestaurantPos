using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Menu;

/// <summary>
/// All writes to <c>recipe_line</c> — what one size consumes.
///
/// The recipe belongs to the <em>variant</em>, not the item, because Half and Full eat different
/// amounts and the schema says so. That is also why the copy-from-another-size operation exists:
/// Full is usually Half doubled, and typing it twice is how the two drift apart.
///
/// Saving replaces the whole recipe rather than diffing it. There is no history on a recipe line
/// and nothing points at one — past sales already wrote their own stock movements, which are
/// independent of whatever the recipe says today.
/// </summary>
public sealed class RecipeAdminService(
    IDbContextFactory<AppDbContext> factory,
    ILogger<RecipeAdminService> logger)
{
    private static readonly Dictionary<string, OperationError> Constraints = new()
    {
        ["ux_recipe_variant_item"] =
            new OperationError("DuplicateIngredient", "That ingredient is already in this recipe.")
    };

    /// <summary>
    /// Replaces the recipe for one size. An empty list is valid and means "no recipe" — that
    /// size then deducts nothing when it sells, which is the right answer for a bottled drink
    /// bought and sold as-is.
    /// </summary>
    public async Task<OperationResult> SaveAsync(
        int variantId, IReadOnlyList<RecipeLineDraft> lines, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var exists = await db.Set<MenuItemVariant>().AsNoTracking()
            .AnyAsync(v => v.Id == variantId, ct);

        if (!exists) return VariantNotFound;

        var prepared = await PrepareAsync(db, lines, ct);
        if (!prepared.Result.Succeeded) return prepared.Result;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Replace rather than diff. Cheap at this size, and it cannot leave an orphan behind
        // the way a partial diff can.
        await db.Set<RecipeLine>()
            .Where(r => r.MenuItemVariantId == variantId)
            .ExecuteDeleteAsync(ct);

        foreach (var line in prepared.Lines)
        {
            db.Set<RecipeLine>().Add(new RecipeLine
            {
                MenuItemVariantId = variantId,
                InventoryItemId = line.InventoryItemId,
                QuantityBase = line.QuantityBase
            });
        }

        var saved = await db.SaveMappedAsync(logger, Constraints, ct);
        if (!saved.Succeeded) return saved;

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }

    /// <summary>
    /// Copies another size's recipe onto this one, optionally scaled.
    ///
    /// The Full-is-Half-doubled case, which is most of them. Scaled quantities are rounded to
    /// three decimals, the same precision the column holds.
    /// </summary>
    public async Task<OperationResult> CopyFromAsync(
        int fromVariantId, int toVariantId, decimal multiplier = 1m, CancellationToken ct = default)
    {
        if (fromVariantId == toVariantId)
        {
            return OperationResult.Fail("SameVariant", "Pick a different size to copy from.");
        }

        if (multiplier <= 0)
        {
            return OperationResult.Fail("BadMultiplier", "Enter a multiplier above zero.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var source = await db.Set<RecipeLine>().AsNoTracking()
            .Where(r => r.MenuItemVariantId == fromVariantId)
            .Select(r => new { r.InventoryItemId, r.QuantityBase })
            .ToListAsync(ct);

        if (source.Count == 0)
        {
            return OperationResult.Fail("EmptySource", "That size has no recipe to copy.");
        }

        var exists = await db.Set<MenuItemVariant>().AsNoTracking()
            .AnyAsync(v => v.Id == toVariantId, ct);

        if (!exists) return VariantNotFound;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        await db.Set<RecipeLine>()
            .Where(r => r.MenuItemVariantId == toVariantId)
            .ExecuteDeleteAsync(ct);

        foreach (var line in source)
        {
            var quantity = decimal.Round(line.QuantityBase * multiplier, 3);

            // A multiplier small enough to round a line to nothing drops it rather than writing
            // a zero, which ck_recipe_quantity_positive would refuse anyway.
            if (quantity <= 0) continue;

            db.Set<RecipeLine>().Add(new RecipeLine
            {
                MenuItemVariantId = toVariantId,
                InventoryItemId = line.InventoryItemId,
                QuantityBase = quantity
            });
        }

        var saved = await db.SaveMappedAsync(logger, Constraints, ct);
        if (!saved.Succeeded) return saved;

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }

    /// <summary>Removes the whole recipe. The size then deducts nothing when it sells.</summary>
    public async Task<OperationResult> ClearAsync(int variantId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        await db.Set<RecipeLine>()
            .Where(r => r.MenuItemVariantId == variantId)
            .ExecuteDeleteAsync(ct);

        return OperationResult.Success;
    }

    /// <summary>
    /// Validates and de-duplicates a set of drafts, ready for insertion.
    ///
    /// Also used when an item is created with its first recipe, which is why it takes a context
    /// rather than opening one.
    /// </summary>
    internal static async Task<(OperationResult Result, List<RecipeLineDraft> Lines)> PrepareAsync(
        AppDbContext db, IReadOnlyList<RecipeLineDraft> lines, CancellationToken ct)
    {
        var kept = lines.Where(l => l.QuantityBase > 0).ToList();

        if (kept.Count == 0) return (OperationResult.Success, []);

        // An ingredient appears once per recipe; a repeat is a bigger quantity, not a second
        // row. ux_recipe_variant_item says the same thing, and merging here means the user
        // never meets that error.
        var merged = kept
            .GroupBy(l => l.InventoryItemId)
            .Select(g =>
            {
                var first = g.First();

                return new RecipeLineDraft
                {
                    InventoryItemId = first.InventoryItemId,
                    Name = first.Name,
                    BaseUnit = first.BaseUnit,
                    AvgCostPerBasePaisa = first.AvgCostPerBasePaisa,
                    QuantityBase = decimal.Round(g.Sum(l => l.QuantityBase), 3)
                };
            })
            .ToList();

        var ids = merged.Select(l => l.InventoryItemId).ToList();

        var live = await db.Set<InventoryItem>().AsNoTracking()
            .Where(i => ids.Contains(i.Id) && i.IsActive)
            .Select(i => i.Id)
            .ToListAsync(ct);

        var missing = merged.FirstOrDefault(l => !live.Contains(l.InventoryItemId));

        if (missing is not null)
        {
            return (OperationResult.Fail(
                "IngredientGone",
                $"{missing.Name} is no longer in your ingredient list. Refresh and try again."), []);
        }

        return (OperationResult.Success, merged);
    }

    private static OperationResult VariantNotFound =>
        OperationResult.Fail("VariantNotFound", "That size no longer exists. Refresh the page.");
}
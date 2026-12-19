using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Orders;

namespace RestaurantPos.Web.Services.Menu;

/// <summary>
/// All writes to <c>menu_item_variant</c> — the one entity where hard deletion is the intended
/// path, because this is where clutter accumulates and nothing reports on a variant by id.
/// </summary>
public sealed class MenuVariantAdminService(
    IDbContextFactory<AppDbContext> factory,
    ILiveOrderProbe liveOrders,
    ILogger<MenuVariantAdminService> logger)
{
    private const int MaxNameLength = 60;

    private static readonly Dictionary<string, OperationError> Constraints = new()
    {
        ["ux_variant_item_name"] =
            new OperationError("DuplicateVariantName", "This item already has a size with that name."),
        ["ux_variant_default_per_item"] =
            new OperationError("DefaultConflict", "Another size is already the default. Refresh and try again."),
        ["ux_variant_code"] = MenuCodeRules.DuplicateError
    };

    public async Task<OperationResult> CreateAsync(
        int itemId, string nameEng, string? nameUr, int pricePaisa, string? code = null,
        CancellationToken ct = default)
    {
        var name = (nameEng ?? "").Trim();
        var urdu = Clean(nameUr);
        var cleanCode = MenuCodeRules.Normalize(code);

        var invalid = Validate(name, urdu, pricePaisa) ?? MenuCodeRules.Validate(cleanCode);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var item = await db.Set<MenuItem>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return ItemNotFound;

        if (await NameTakenAsync(db, itemId, name, excludeId: null, ct))
        {
            return DuplicateName(name);
        }

        var codeClash = await MenuCodeRules.FindClashAsync(db, cleanCode, excludeVariantId: null, excludeDealId: null, ct);
        if (codeClash is not null) return codeClash;

        var siblings = await db.Set<MenuItemVariant>()
            .Where(v => v.MenuItemId == itemId)
            .Select(v => v.SortOrder)
            .ToListAsync(ct);

        db.Add(new MenuItemVariant
        {
            MenuItemId = itemId,
            NameEng = name,
            NameUr = urdu,
            PricePaisa = pricePaisa,
            Code = cleanCode,
            // First one in is forced default; the partial unique index tolerates exactly one.
            IsDefault = siblings.Count == 0,
            IsAvailable = true,
            SortOrder = siblings.Count == 0 ? 0 : siblings.Max() + 1,
            CreatedAtUtc = DateTime.UtcNow
        });

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Price editing is unconditionally safe and that is the whole point of the snapshot
    /// design: order lines hold their own unit_price_paisa, so a price changed at 3pm leaves
    /// the 2pm bills untouched. No freeze window, no close-the-day rule.
    /// </summary>
    public async Task<OperationResult> UpdateAsync(
        int id, string nameEng, string? nameUr, int pricePaisa, string? code = null,
        CancellationToken ct = default)
    {
        var name = (nameEng ?? "").Trim();
        var urdu = Clean(nameUr);
        var cleanCode = MenuCodeRules.Normalize(code);

        var invalid = Validate(name, urdu, pricePaisa) ?? MenuCodeRules.Validate(cleanCode);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var variant = await db.Set<MenuItemVariant>().FirstOrDefaultAsync(v => v.Id == id, ct);
        if (variant is null) return NotFound;

        if (await NameTakenAsync(db, variant.MenuItemId, name, excludeId: id, ct))
        {
            return DuplicateName(name);
        }

        var codeClash = await MenuCodeRules.FindClashAsync(db, cleanCode, excludeVariantId: id, excludeDealId: null, ct);
        if (codeClash is not null) return codeClash;

        variant.NameEng = name;
        variant.NameUr = urdu;
        variant.PricePaisa = pricePaisa;
        variant.Code = cleanCode;
        variant.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    public async Task<OperationResult> SetAvailableAsync(
        int id, bool available, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var variant = await db.Set<MenuItemVariant>().FirstOrDefaultAsync(v => v.Id == id, ct);
        if (variant is null) return NotFound;
        if (variant.IsAvailable == available) return OperationResult.Success;

        variant.IsAvailable = available;
        variant.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Clearing the old default and setting the new one are two statements, and
    /// ux_variant_default_per_item is checked after each. They are sequenced explicitly through
    /// ExecuteUpdate inside a transaction — leaving the order to the change tracker would fail
    /// roughly half the time.
    /// </summary>
    public async Task<OperationResult> SetDefaultAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var variant = await db.Set<MenuItemVariant>().AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == id, ct);

        if (variant is null) return NotFound;
        if (variant.IsDefault) return OperationResult.Success;

        var now = DateTime.UtcNow;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        await db.Set<MenuItemVariant>()
            .Where(v => v.MenuItemId == variant.MenuItemId && v.IsDefault && v.Id != id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(v => v.IsDefault, false)
                .SetProperty(v => v.UpdatedAtUtc, (DateTime?)now), ct);

        await db.Set<MenuItemVariant>()
            .Where(v => v.Id == id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(v => v.IsDefault, true)
                .SetProperty(v => v.UpdatedAtUtc, (DateTime?)now), ct);

        await tx.CommitAsync(ct);

        return OperationResult.Success;
    }

    /// <summary>
    /// Hard delete. order_item.menu_item_variant_id is SetNull, so a historical line loses only
    /// its drill-down link — the item id, the names and the price it charged are its own.
    /// </summary>
    public async Task<OperationResult> DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var variant = await db.Set<MenuItemVariant>().FirstOrDefaultAsync(v => v.Id == id, ct);
        if (variant is null) return NotFound;

        // Gate 1 — the bill is still being edited and the UI may re-read this row.
        if (await liveOrders.VariantInLiveOrderAsync(id, ct))
        {
            return OperationResult.Fail(
                "VariantInLiveOrder", "This size is on a live order. Close that bill first.");
        }

        // Gate 2 — every item keeps at least one variant.
        var siblings = await db.Set<MenuItemVariant>()
            .Where(v => v.MenuItemId == variant.MenuItemId && v.Id != id)
            .OrderBy(v => v.SortOrder)
            .ThenBy(v => v.Id)
            .ToListAsync(ct);

        if (siblings.Count == 0)
        {
            return OperationResult.Fail(
                "LastVariant",
                "An item must have at least one size. Delete the item instead, or add another size first.");
        }

        // Gate 3 — Restrict on deal_item would throw anyway; catching it here names the deals.
        var deals = await db.Set<DealItem>().AsNoTracking()
            .Where(di => di.MenuItemVariantId == id)
            .Select(di => di.Deal.NameEng)
            .Distinct()
            .ToListAsync(ct);

        if (deals.Count > 0)
        {
            return OperationResult.Fail(
                "VariantInDeal", $"Used in: {string.Join(", ", deals)}. Remove it from these first.");
        }

        var wasDefault = variant.IsDefault;
        var heir = siblings[0];

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        db.Remove(variant);
        await db.SaveChangesAsync(ct);

        // Gate 4 — promote automatically rather than making the owner do it. Two saves, not
        // one, because the partial unique index will not have both defaults alive at once.
        if (wasDefault)
        {
            heir.IsDefault = true;
            heir.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);

        return OperationResult.Success;
    }

    public async Task<OperationResult> MoveAsync(int id, bool up, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var variant = await db.Set<MenuItemVariant>().AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == id, ct);

        if (variant is null) return NotFound;

        var all = await db.Set<MenuItemVariant>()
            .Where(v => v.MenuItemId == variant.MenuItemId)
            .OrderBy(v => v.SortOrder)
            .ThenBy(v => v.NameEng)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].SortOrder == i) continue;

            all[i].SortOrder = i;
            all[i].UpdatedAtUtc = now;
        }

        var index = all.FindIndex(v => v.Id == id);
        var target = up ? index - 1 : index + 1;

        if (target >= 0 && target < all.Count)
        {
            (all[index].SortOrder, all[target].SortOrder) =
                (all[target].SortOrder, all[index].SortOrder);

            all[index].UpdatedAtUtc = now;
            all[target].UpdatedAtUtc = now;
        }

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    // ---- helpers ----

    private static OperationResult NotFound =>
        OperationResult.Fail("VariantNotFound", "That size no longer exists. Refresh the page.");

    private static OperationResult ItemNotFound =>
        OperationResult.Fail("ItemNotFound", "That item no longer exists. Refresh the page.");

    private static OperationResult DuplicateName(string name) =>
        OperationResult.Fail("DuplicateVariantName", $"This item already has a size called {name}.");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static OperationResult? Validate(string nameEng, string? nameUr, int pricePaisa)
    {
        if (nameEng.Length == 0)
        {
            return OperationResult.Fail("VariantNameRequired", "Enter a size name.");
        }

        if (nameEng.Length > MaxNameLength)
        {
            return OperationResult.Fail(
                "VariantNameRequired", $"Size name must be {MaxNameLength} characters or fewer.");
        }

        if (nameUr is { Length: > MaxNameLength })
        {
            return OperationResult.Fail(
                "NameUrTooLong", $"Urdu name must be {MaxNameLength} characters or fewer.");
        }

        // ck_variant_price_non_negative says the same thing at the database level.
        if (pricePaisa < 0)
        {
            return OperationResult.Fail("InvalidPrice", "Enter a price of zero or more.");
        }

        return null;
    }

    private static async Task<bool> NameTakenAsync(
        AppDbContext db, int itemId, string name, int? excludeId, CancellationToken ct)
    {
        var lowered = name.ToLower();

        return await db.Set<MenuItemVariant>().AsNoTracking()
            .AnyAsync(v => v.MenuItemId == itemId
                           && v.NameEng.ToLower() == lowered
                           && (excludeId == null || v.Id != excludeId), ct);
    }
}
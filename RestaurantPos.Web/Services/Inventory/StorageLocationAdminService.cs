using Microsoft.EntityFrameworkCore;
using Npgsql;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Inventory;

/// <summary>
/// All writes to <c>storage_location</c>.
///
/// The table carries two booleans that look similar and behave nothing alike.
///
/// <c>AllowsNegative</c> is what kind of room this is — a service point may run short, a store
/// room may not. It is copied onto every <c>inventory_stock</c> row and held there by a composite
/// FK with ON UPDATE CASCADE, so changing it is one UPDATE that propagates and re-checks
/// <c>ck_stock_non_negative</c> on every row it touches.
///
/// <c>IsSalesPoint</c> is where recipes deduct from. It is copied nowhere, so moving it is two
/// UPDATEs on this table and nothing else — which is the whole reason the two flags were split.
/// </summary>
public sealed class StorageLocationAdminService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    ILogger<StorageLocationAdminService> logger)
{
    private const int MaxNameLength = 50;

    private static readonly Dictionary<string, OperationError> Constraints = new()
    {
        ["ux_storage_location_name"] =
            new OperationError("DuplicateName", "A location with that name already exists."),
        ["ix_storage_location_is_sales_point"] =
            new OperationError("SalesPointTaken", "Another location is already the sales point."),
        ["ix_storage_location_is_default_receiving"] =
            new OperationError("DefaultTaken", "Another location is already the default for deliveries.")
    };

    /// <summary>
    /// Creates a location and back-fills a zero stock row for every active item, in one
    /// transaction — so a location never exists that some items are invisible in.
    /// </summary>
    /// <param name="allowsNegative">
    /// True for a service point (kitchen, bar), false for storage (store room, cold room).
    /// Effectively permanent: see <see cref="ChangeKindAsync"/>.
    /// </param>
    public async Task<(OperationResult Result, int LocationId)> CreateAsync(
        string name, bool allowsNegative, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return (OwnerOnly, 0);

        var clean = (name ?? "").Trim();

        var invalid = Validate(clean);
        if (invalid is not null) return (invalid, 0);

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (await NameTakenAsync(db, clean, excludeId: null, ct)) return (DuplicateName(clean), 0);

        var location = new StorageLocation
        {
            Name = clean,
            AllowsNegative = allowsNegative,
            IsSalesPoint = false,
            IsDefaultReceiving = false,
            IsActive = true,
            SortOrder = await NextSortOrderAsync(db, ct),
            CreatedAtUtc = DateTime.UtcNow
        };

        db.Set<StorageLocation>().Add(location);

        var saved = await db.SaveMappedAsync(logger, Constraints, ct);
        if (!saved.Succeeded) return (saved, 0);

        await StockService.EnsureRowsForLocationAsync(db, location.Id, ct);
        await db.SaveChangesAsync(ct);

        await tx.CommitAsync(ct);
        return (OperationResult.Success, location.Id);
    }

    /// <summary>Name and order. Neither is snapshotted anywhere, so both are always editable.</summary>
    public async Task<OperationResult> RenameAsync(
        int id, string name, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        var clean = (name ?? "").Trim();

        var invalid = Validate(clean);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var location = await db.Set<StorageLocation>().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (location is null) return NotFound;

        if (await NameTakenAsync(db, clean, excludeId: id, ct)) return DuplicateName(clean);

        location.Name = clean;
        location.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Moves where recipes deduct from. Two UPDATEs, one transaction, nothing else touched.
    ///
    /// Cleared before it is set, explicitly rather than in one SaveChanges, because the partial
    /// unique index allows exactly one row with the flag and EF gives no guarantee about which
    /// UPDATE it sends first.
    /// </summary>
    public async Task<OperationResult> SetSalesPointAsync(int id, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var location = await db.Set<StorageLocation>().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (location is null) return NotFound;
        if (location.IsSalesPoint) return OperationResult.Success;

        if (!location.IsActive)
        {
            return OperationResult.Fail("Inactive", $"{location.Name} is hidden. Restore it first.");
        }

        // Sales are never blocked, so the room they come out of has to be able to run short.
        // ck_location_sales_point_allows_negative refuses this too; the message is the point.
        if (!location.AllowsNegative)
        {
            return OperationResult.Fail(
                "NotAServicePoint",
                $"{location.Name} is a storage room. Only a service point can be the sales point.");
        }

        await db.Set<StorageLocation>()
            .Where(l => l.IsSalesPoint)
            .ExecuteUpdateAsync(u => u.SetProperty(l => l.IsSalesPoint, false), ct);

        location.IsSalesPoint = true;
        location.UpdatedAtUtc = DateTime.UtcNow;

        var saved = await db.SaveMappedAsync(logger, Constraints, ct);
        if (!saved.Succeeded) return saved;

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }

    /// <summary>Which location a new purchase pre-selects. Pure convenience, no gate.</summary>
    public async Task<OperationResult> SetDefaultReceivingAsync(int id, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var location = await db.Set<StorageLocation>().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (location is null) return NotFound;
        if (location.IsDefaultReceiving) return OperationResult.Success;

        if (!location.IsActive)
        {
            return OperationResult.Fail("Inactive", $"{location.Name} is hidden. Restore it first.");
        }

        await db.Set<StorageLocation>()
            .Where(l => l.IsDefaultReceiving)
            .ExecuteUpdateAsync(u => u.SetProperty(l => l.IsDefaultReceiving, false), ct);

        location.IsDefaultReceiving = true;
        location.UpdatedAtUtc = DateTime.UtcNow;

        var saved = await db.SaveMappedAsync(logger, Constraints, ct);
        if (!saved.Succeeded) return saved;

        await tx.CommitAsync(ct);
        return OperationResult.Success;
    }

    /// <summary>
    /// Converts a storage room into a service point or back.
    ///
    /// Storage to service point always works — loosening a rule cannot break it. Service point to
    /// storage only works while the room holds no negative balance, and that is enforced by the
    /// database, not here: the flag cascades onto every <c>inventory_stock</c> row and
    /// <c>ck_stock_non_negative</c> re-evaluates on each one, so the transaction aborts by itself.
    ///
    /// The catch block does not re-implement that check. It only asks the database *which* items
    /// were negative, so the refusal can name them instead of quoting a constraint. A second copy
    /// of the rule in C# is a second place for it to drift.
    /// </summary>
    public async Task<OperationResult> ChangeKindAsync(
        int id, bool allowsNegative, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var location = await db.Set<StorageLocation>().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (location is null) return NotFound;
        if (location.AllowsNegative == allowsNegative) return OperationResult.Success;

        if (location.IsSalesPoint && !allowsNegative)
        {
            return OperationResult.Fail(
                "IsSalesPoint",
                $"{location.Name} is where sales deduct from. Move the sales point elsewhere first.");
        }

        location.AllowsNegative = allowsNegative;
        location.UpdatedAtUtc = DateTime.UtcNow;

        try
        {
            await db.SaveChangesAsync(ct);
            return OperationResult.Success;
        }
        catch (DbUpdateException ex)
            when (ex.InnerException is PostgresException { SqlState: "23514" } pg
                  && pg.ConstraintName == "ck_stock_non_negative")
        {
            logger.LogInformation(
                "Refused to convert location {LocationId} to storage: negative balances present", id);

            var short_ = await db.Set<InventoryStock>().AsNoTracking()
                .Where(s => s.StorageLocationId == id && s.QuantityBase < 0)
                .Select(s => new { s.InventoryItem.Name, s.QuantityBase })
                .Take(3)
                .ToListAsync(ct);

            var named = string.Join(", ", short_.Select(s => $"{s.Name} ({s.QuantityBase:0.###})"));

            return OperationResult.Fail(
                "NegativeStock",
                $"{location.Name} is showing less than zero of: {named}. " +
                "Count those first, or transfer stock in.");
        }
    }

    /// <summary>
    /// Soft delete. Locations are never hard-deleted — Restrict from stock, movements, transfers
    /// and purchases means every one of them would refuse anyway.
    /// </summary>
    public async Task<OperationResult> SetActiveAsync(
        int id, bool active, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var location = await db.Set<StorageLocation>().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (location is null) return NotFound;
        if (location.IsActive == active) return OperationResult.Success;

        if (!active)
        {
            if (location.IsSalesPoint)
            {
                return OperationResult.Fail(
                    "IsSalesPoint", "This is where sales deduct from. Move the sales point first.");
            }

            if (location.IsDefaultReceiving)
            {
                return OperationResult.Fail(
                    "IsDefaultReceiving", "Deliveries default here. Point that at another location first.");
            }

            // Hiding a room that still has stock in it hides the stock, and the valuation would
            // quietly stop matching what is on the shelves.
            var holding = await db.Set<InventoryStock>().AsNoTracking()
                .CountAsync(s => s.StorageLocationId == id && s.QuantityBase != 0, ct);

            if (holding > 0)
            {
                return OperationResult.Fail(
                    "HasStock",
                    $"{location.Name} still holds {holding} item{(holding == 1 ? "" : "s")}. " +
                    "Transfer them out first.");
            }
        }

        location.IsActive = active;
        location.UpdatedAtUtc = DateTime.UtcNow;

        if (active)
        {
            // Items created while this location was hidden have no row here yet.
            await StockService.EnsureRowsForLocationAsync(db, id, ct);
        }

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    public async Task<OperationResult> MoveAsync(int id, bool up, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var all = await db.Set<StorageLocation>()
            .OrderBy(l => l.SortOrder)
            .ThenBy(l => l.Name)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;

        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].SortOrder == i) continue;

            all[i].SortOrder = i;
            all[i].UpdatedAtUtc = now;
        }

        var index = all.FindIndex(l => l.Id == id);
        if (index < 0) return NotFound;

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

    private static OperationResult? Validate(string name) =>
        name.Length switch
        {
            0 => OperationResult.Fail("NameRequired", "Enter a name."),
            > MaxNameLength => OperationResult.Fail(
                "NameRequired", $"Name must be {MaxNameLength} characters or fewer."),
            _ => null
        };

    private static async Task<bool> NameTakenAsync(
        AppDbContext db, string name, int? excludeId, CancellationToken ct)
    {
        var lowered = name.ToLower();

        return await db.Set<StorageLocation>().AsNoTracking()
            .AnyAsync(l => l.Name.ToLower() == lowered && (excludeId == null || l.Id != excludeId), ct);
    }

    private static async Task<int> NextSortOrderAsync(AppDbContext db, CancellationToken ct) =>
        (await db.Set<StorageLocation>().Select(l => (int?)l.SortOrder).MaxAsync(ct) ?? -1) + 1;

    private static OperationResult NotFound =>
        OperationResult.Fail("NotFound", "That location no longer exists. Refresh the page.");

    private static OperationResult DuplicateName(string name) =>
        OperationResult.Fail("DuplicateName", $"There's already a location called {name}.");

    private static OperationResult OwnerOnly =>
        OperationResult.Fail("Forbidden", "Only the owner can manage storage locations.");
}
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data.Seeding;

/// <summary>
/// Creates the rows the application cannot function without. Runs on every startup and
/// is idempotent at each step, so it is safe on a fresh database and a no-op afterwards.
///
/// Order matters: BusinessDay.OpenedByUserId is required and Restrict-FK'd to a user,
/// so the owner account must exist before the first day can be opened. Storage locations
/// must exist before the first purchase or the first KOT, because both resolve a location
/// by flag and neither has a fallback.
/// </summary>
public static class DatabaseSeeder
{
    public static async Task SeedAsync(IServiceProvider services, CancellationToken ct = default)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseSeeder");
        var config = services.GetRequiredService<IConfiguration>();
        var options = config.GetSection(SeedOptions.SectionName).Get<SeedOptions>() ?? new SeedOptions();

        await SeedRolesAsync(services, logger, ct);
        var ownerId = await SeedOwnerAsync(services, options, logger, ct);
        await SeedRestaurantSettingsAsync(services, options, logger, ct);
        await SeedStorageLocationsAsync(services, logger, ct);
        await SeedInventoryCategoryAsync(services, logger, ct);
        await SeedDocumentCountersAsync(services, logger, ct);
        await SeedFirstBusinessDayAsync(services, ownerId, logger, ct);
    }

    // ---------------------------------------------------------------- roles

    private static async Task SeedRolesAsync(
        IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        var roleManager = services.GetRequiredService<RoleManager<IdentityRole>>();

        foreach (var role in Roles.All)
        {
            if (await roleManager.RoleExistsAsync(role)) continue;

            var result = await roleManager.CreateAsync(new IdentityRole(role));
            Ensure(result, $"create role '{role}'");
            logger.LogInformation("Seeded role {Role}.", role);
        }
    }

    // ---------------------------------------------------------------- owner

    /// <returns>The id of the owner account, existing or newly created.</returns>
    private static async Task<string> SeedOwnerAsync(
        IServiceProvider services, SeedOptions options, ILogger logger, CancellationToken ct)
    {
        var userManager = services.GetRequiredService<UserManager<ApplicationUser>>();

        // Check the role, not a username. The real invariant is "at least one owner
        // exists" - looking up a hardcoded username breaks the moment someone renames
        // the account, and then the seeder tries to create a duplicate on every start.
        var existingOwners = await userManager.GetUsersInRoleAsync(Roles.Owner);
        if (existingOwners.Count > 0)
        {
            return existingOwners[0].Id;
        }

        var password = options.Owner.Password;
        if (string.IsNullOrWhiteSpace(password))
        {
            password = "ChangeMe123!";
            logger.LogWarning(
                "No Seed:Owner:Password configured. Using the default password. " +
                "Set one in configuration before deploying to the restaurant.");
        }

        var owner = new ApplicationUser
        {
            UserName = options.Owner.UserName,
            Email = options.Owner.Email,
            EmailConfirmed = true,
            DisplayName = options.Owner.DisplayName,
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        };

        Ensure(await userManager.CreateAsync(owner, password), "create the owner account");
        Ensure(await userManager.AddToRoleAsync(owner, Roles.Owner), "assign the Owner role");

        logger.LogInformation("Seeded owner account {UserName}.", owner.UserName);
        return owner.Id;
    }

    // ------------------------------------------------------------- settings

    private static async Task SeedRestaurantSettingsAsync(
        IServiceProvider services, SeedOptions options, ILogger logger, CancellationToken ct)
    {
        await using var db = await services
            .GetRequiredService<IDbContextFactory<AppDbContext>>()
            .CreateDbContextAsync(ct);

        if (await db.Settings.AnyAsync(ct)) return;

        db.Settings.Add(new RestaurantSettings
        {
            Id = 1,                                   // singleton, enforced by check constraint
            RestaurantName = options.Restaurant.Name,
            Address = options.Restaurant.Address,
            Phone = options.Restaurant.Phone,
            ServiceChargeType = ChargeType.None,      // owner configures these in the UI
            TaxType = ChargeType.None,
            PurchaseTaxEnabled = false,               // most restaurants do not track it
            UpdatedAtUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded restaurant settings for {Name}.", options.Restaurant.Name);
    }

    // ----------------------------------------------------- storage locations

    /// <summary>
    /// The two locations Phase 1 hard-coded, now rows. Seeding them is not optional: purchases
    /// resolve a default receiving location by flag and KOT deduction resolves the sales point
    /// by flag, and neither has a fallback path.
    ///
    /// Kitchen is a service point, so it may run short. Store is not, so it cannot.
    /// </summary>
    private static async Task SeedStorageLocationsAsync(
        IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        await using var db = await services
            .GetRequiredService<IDbContextFactory<AppDbContext>>()
            .CreateDbContextAsync(ct);

        if (await db.StorageLocations.AnyAsync(ct)) return;

        var now = DateTime.UtcNow;

        db.StorageLocations.AddRange(
            new StorageLocation
            {
                Name = "Store",
                AllowsNegative = false,
                IsSalesPoint = false,
                IsDefaultReceiving = true,
                SortOrder = 0,
                CreatedAtUtc = now
            },
            new StorageLocation
            {
                Name = "Kitchen",
                AllowsNegative = true,
                IsSalesPoint = true,
                IsDefaultReceiving = false,
                SortOrder = 1,
                CreatedAtUtc = now
            });

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded storage locations Store and Kitchen.");
    }

    // --------------------------------------------------- inventory category

    /// <summary>
    /// InventoryItem.InventoryCategoryId is required, so at least one category must exist
    /// before the Owner can add a single ingredient.
    /// </summary>
    private static async Task SeedInventoryCategoryAsync(
        IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        await using var db = await services
            .GetRequiredService<IDbContextFactory<AppDbContext>>()
            .CreateDbContextAsync(ct);

        if (await db.InventoryCategories.AnyAsync(ct)) return;

        db.InventoryCategories.Add(new InventoryCategory
        {
            Name = "Uncategorised",
            SortOrder = 0,
            CreatedAtUtc = DateTime.UtcNow
        });

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded the default inventory category.");
    }

    // ---------------------------------------------------- document counters

    /// <summary>
    /// One row per document type. Missing rows are added individually rather than skipping
    /// the whole step, so adding a fourth document type later seeds cleanly on an existing
    /// installation.
    /// </summary>
    private static async Task SeedDocumentCountersAsync(
        IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        await using var db = await services
            .GetRequiredService<IDbContextFactory<AppDbContext>>()
            .CreateDbContextAsync(ct);

        var existing = await db.DocumentCounters
            .Select(c => c.Key)
            .ToListAsync(ct);

        var missing = DocumentCounter.All.Except(existing).ToList();
        if (missing.Count == 0) return;

        foreach (var key in missing)
        {
            db.DocumentCounters.Add(new DocumentCounter { Key = key, NextNumber = 1 });
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded document counters: {Keys}.", string.Join(", ", missing));
    }

    // --------------------------------------------------------- business day

    private static async Task SeedFirstBusinessDayAsync(
        IServiceProvider services, string ownerId, ILogger logger, CancellationToken ct)
    {
        await using var db = await services
            .GetRequiredService<IDbContextFactory<AppDbContext>>()
            .CreateDbContextAsync(ct);

        if (await db.BusinessDays.AnyAsync(d => d.Status == BusinessDayStatus.Open, ct)) return;

        // Days exist but none is open. Rollover is atomic, so this should be unreachable -
        // but leaving it unhandled means an app that cannot take a single order.
        if (await db.BusinessDays.AnyAsync(ct))
        {
            logger.LogError(
                "No open business day found although closed days exist. Opening a recovery " +
                "day - check the rollover logic and the last closed day's figures.");
        }

        var now = DateTime.UtcNow;

        db.BusinessDays.Add(new BusinessDay
        {
            // Local date, because a session opened at 2pm and closed at 3am belongs to
            // the day it started - which is what the owner means by "today".
            BusinessDate = DateOnly.FromDateTime(DateTime.Now),
            OpenedAtUtc = now,
            Status = BusinessDayStatus.Open,
            OpenedByUserId = ownerId,
            NextOrderNum = 1
        });

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Opened the first business day.");
    }

    // --------------------------------------------------------------- helper

    /// <summary>
    /// Identity returns failures as a result object rather than throwing. Ignoring them
    /// is how a failed insert turns into a foreign key violation three lines later.
    /// </summary>
    private static void Ensure(IdentityResult result, string action)
    {
        if (result.Succeeded) return;

        var errors = string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Description}"));
        throw new InvalidOperationException($"Seeding failed - could not {action}. {errors}");
    }
}
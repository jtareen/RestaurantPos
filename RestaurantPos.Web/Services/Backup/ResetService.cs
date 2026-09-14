using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Options;
using Npgsql;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Identity;
using RestaurantPos.Data.Seeding;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Media;

namespace RestaurantPos.Web.Services.Backup;

public enum ResetKind
{
    /// <summary>
    /// Wipes trading history and starts the books at zero, keeping the menu, tables, staff,
    /// suppliers and settings. What a restaurant wants after training staff on real hardware.
    /// </summary>
    ClearTrading,

    /// <summary>
    /// Back to a fresh installation: schema dropped, migrations re-run, defaults seeded, images
    /// deleted. Everything the owner ever typed in is gone.
    /// </summary>
    Factory
}

public sealed record ResetOutcome(bool Succeeded, string? Error, string? SafetyBackup);

/// <summary>
/// The destructive half of the backup module. Deliberately in the same namespace as
/// <see cref="BackupService"/>, because every path through here starts by calling it — a reset
/// that cannot be undone is not something to offer behind a button.
/// </summary>
public sealed class ResetService
{
    /// <summary>
    /// Cleared by <see cref="ResetKind.ClearTrading"/>, in no particular order — one TRUNCATE
    /// with CASCADE handles the dependencies.
    ///
    /// CLR types rather than table names: the snake-case convention decides the real names, and
    /// a hardcoded list would silently stop matching the first time one is renamed.
    /// </summary>
    private static readonly Type[] TradingTables =
    [
        typeof(CustomerOrder),
        typeof(OrderItem),
        typeof(BusinessDay),
        typeof(Expense),
        typeof(Purchase),
        typeof(PurchaseLine),
        typeof(PurchaseReturn),
        typeof(PurchaseReturnLine),
        typeof(SupplierPayment),
        typeof(PaymentAllocation),
        typeof(SupplierLedgerEntry),
        typeof(StockMovement),
        typeof(StockTransfer),
        typeof(StockBatch),
        typeof(DocumentCounter)
    ];

    // Deliberately NOT truncated, and each for its own reason:
    //
    //   InventoryStock  — one row is expected to exist for every active item at every active
    //                     location, and read paths never handle a missing one. Zeroed instead.
    //   InventoryItem   — AvgCostPerBasePaisa is a moving average fed by purchases. The purchases
    //                     go, so the average has to go with them or the first costing report
    //                     after a "fresh start" quotes last month's prices.
    //   Supplier        — carries no balance column at all; the balance is a SUM over
    //                     SupplierLedgerEntry, which is truncated. Nothing to reset.
    //   DiningTable     — occupancy is derived from live orders, not stored.

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly IDbContextFactory<AppDbContext> _contexts;
    private readonly IServiceProvider _services;
    private readonly BackupService _backups;
    private readonly BackupSettingsStore _backupSettings;
    private readonly MaintenanceState _maintenance;
    private readonly IAppRestarter _restarter;
    private readonly CacheFlusher _caches;
    private readonly ImageStorageService _media;
    private readonly UserManager<ApplicationUser> _users;
    private readonly CurrentUser _currentUser;
    private readonly ImageOptions _images;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ResetService> _logger;

    public ResetService(
        IDbContextFactory<AppDbContext> contexts,
        IServiceProvider services,
        BackupService backups,
        BackupSettingsStore backupSettings,
        MaintenanceState maintenance,
        IAppRestarter restarter,
        CacheFlusher caches,
        ImageStorageService media,
        UserManager<ApplicationUser> users,
        CurrentUser currentUser,
        IOptions<ImageOptions> images,
        IConfiguration configuration,
        ILogger<ResetService> logger)
    {
        _contexts = contexts;
        _services = services;
        _backups = backups;
        _backupSettings = backupSettings;
        _maintenance = maintenance;
        _restarter = restarter;
        _caches = caches;
        _media = media;
        _users = users;
        _currentUser = currentUser;
        _images = images.Value;
        _configuration = configuration;
        _logger = logger;
    }

    public string? Status { get; private set; }

    /// <summary>What the owner has to type. Not the word "yes" — this must cost a moment's thought.</summary>
    public static string ConfirmationWord(ResetKind kind) =>
        kind == ResetKind.Factory ? "ERASE EVERYTHING" : "CLEAR TRADING";

    public async Task<ResetOutcome> ResetAsync(
        ResetKind kind, string typedConfirmation, string password, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);

        var entered = false;

        try
        {
            // Three independent gates. Any one of them alone is something a tired owner can get
            // through by reflex at midnight; all three is not.
            if (!string.Equals(typedConfirmation?.Trim(), ConfirmationWord(kind), StringComparison.Ordinal))
            {
                return new ResetOutcome(false, "The confirmation text didn't match.", null);
            }

            var (userId, isOwner) = await _currentUser.GetAsync();

            if (userId is null || !isOwner)
            {
                return new ResetOutcome(false, "Only the owner can do this.", null);
            }

            var user = await _users.FindByIdAsync(userId);

            if (user is null || !await _users.CheckPasswordAsync(user, password ?? ""))
            {
                return new ResetOutcome(false, "That password isn't right.", null);
            }

            Status = "Taking a backup first";

            var safety = await _backups.CreateAsync(
                new BackupRequest { Trigger = BackupTrigger.PreReset }, ct);

            if (!safety.Succeeded)
            {
                return new ResetOutcome(false,
                    $"Couldn't take a backup first, so nothing was changed. {safety.Error}", null);
            }

            _logger.LogWarning(
                "{Kind} reset starting; safety backup is {Safety}", kind, safety.FileName);

            _maintenance.Enter(kind == ResetKind.Factory
                ? "Resetting the till to a fresh installation."
                : "Clearing trading history.");

            entered = true;

            await TerminateOtherConnectionsAsync(ct);

            if (kind == ResetKind.Factory)
            {
                Status = "Erasing everything";
                _maintenance.Update("Erasing the database.");

                await FactoryAsync(ct);
            }
            else
            {
                Status = "Clearing trading history";
                _maintenance.Update("Clearing trading history.");

                await ClearTradingAsync(ct);
            }

            Status = "Setting up defaults";
            _maintenance.Update("Setting up defaults.");

            await SeedAsync(ct);

            Status = "Finishing";

            await _caches.FlushAsync(ct);

            _logger.LogWarning("{Kind} reset finished", kind);

            _maintenance.Update("Done. Restarting.");

            await _restarter.RestartAsync(ct);

            return new ResetOutcome(true, null, safety.FileName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Kind} reset failed", kind);

            if (entered) _maintenance.Exit();

            return new ResetOutcome(false, ex.Message, null);
        }
        finally
        {
            Status = null;
            Gate.Release();
        }
    }

    // ---- the two flavours ----

    /// <summary>
    /// One TRUNCATE for the whole set. Separate DELETEs would have to be ordered by foreign key
    /// and would leave the sequences where they were, so the first order after a "fresh start"
    /// would be number 4,182.
    /// </summary>
    private async Task ClearTradingAsync(CancellationToken ct)
    {
        await using var db = await _contexts.CreateDbContextAsync(ct);

        var tables = TradingTables
            .Select(type => db.Model.FindEntityType(type)?.GetTableName())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => $"\"{name}\"")
            .ToList();

        if (tables.Count == 0)
        {
            throw new InvalidOperationException("Couldn't resolve the tables to clear.");
        }

        var sql = $"TRUNCATE TABLE {string.Join(", ", tables)} RESTART IDENTITY CASCADE";

        _logger.LogWarning("Clearing trading tables: {Sql}", sql);

        await db.Database.ExecuteSqlRawAsync(sql, ct);

        await ZeroDerivedFiguresAsync(db, ct);
    }

    /// <summary>
    /// Figures that live on tables the clear keeps but are computed from tables it empties.
    /// Missing these is what leaves a "fresh" system showing stock it doesn't have.
    /// </summary>
    private async Task ZeroDerivedFiguresAsync(AppDbContext db, CancellationToken ct)
    {
        // UPDATE rather than DELETE: the rows themselves are an invariant — one per item per
        // location — and the per-location low-stock thresholds on them are the owner's settings,
        // not trading data.
        var stock = Table<InventoryStock>(db);
        var quantity = Column<InventoryStock>(db, nameof(InventoryStock.QuantityBase));
        var stockUpdated = Column<InventoryStock>(db, nameof(InventoryStock.UpdatedAtUtc));

        var items = Table<InventoryItem>(db);
        var avgCost = Column<InventoryItem>(db, nameof(InventoryItem.AvgCostPerBasePaisa));

        // EF1002 suppressed, not worked around. Table and column names are SQL identifiers, and
        // identifiers cannot be parameterised — no provider supports it. The values come from
        // db.Model, quoted by Table<T> and Column<T>, and never from user input, so there is
        // nothing here for a parameter to protect.
#pragma warning disable EF1002
        await db.Database.ExecuteSqlRawAsync(
            $"UPDATE {stock} SET {quantity} = 0, {stockUpdated} = NOW() AT TIME ZONE 'UTC'", ct);

        await db.Database.ExecuteSqlRawAsync($"UPDATE {items} SET {avgCost} = 0", ct);
#pragma warning restore EF1002

        _logger.LogWarning("Zeroed stock levels and average costs");
    }

    /// <summary>
    /// Real table and column names from the EF model. The snake-case convention decides them, so
    /// reading them back is the only way a rename here can't silently stop matching.
    /// </summary>
    private static string Table<T>(AppDbContext db)
    {
        var entity = db.Model.FindEntityType(typeof(T))
            ?? throw new InvalidOperationException($"{typeof(T).Name} isn't mapped.");

        return $"\"{entity.GetTableName()}\"";
    }

    private static string Column<T>(AppDbContext db, string propertyName)
    {
        var entity = db.Model.FindEntityType(typeof(T))
            ?? throw new InvalidOperationException($"{typeof(T).Name} isn't mapped.");

        var store = StoreObjectIdentifier.Create(entity, StoreObjectType.Table)
            ?? throw new InvalidOperationException($"{typeof(T).Name} has no table.");

        var property = entity.FindProperty(propertyName)
            ?? throw new InvalidOperationException($"{typeof(T).Name}.{propertyName} isn't mapped.");

        return $"\"{property.GetColumnName(store)}\"";
    }

    /// <summary>
    /// Dropping the schema rather than the database: the app is connected to it, and dropping a
    /// database you are attached to is not possible. This leaves the connection valid and takes
    /// __EFMigrationsHistory with it, so MigrateAsync rebuilds from nothing.
    /// </summary>
    private async Task FactoryAsync(CancellationToken ct)
    {
        // Held across the drop and written back afterwards. Without this, the destinations go
        // back to defaults and the safety backup taken moments ago — which may well be on a USB
        // or a folder the owner chose — stops being listed in the Restore panel. The one time
        // someone needs that file is right after a factory reset they regret.
        var destinations = BackupSettingsStore.Clone(_backupSettings.Current);

        await using (var db = await _contexts.CreateDbContextAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync(
                "DROP SCHEMA public CASCADE; CREATE SCHEMA public;", ct);
        }

        NpgsqlConnection.ClearAllPools();

        await using (var db = await _contexts.CreateDbContextAsync(ct))
        {
            await db.Database.MigrateAsync(ct);
        }

        await _backupSettings.SaveAsync(destinations, ct);

        WipeMedia();
    }

    /// <summary>
    /// Only on a factory reset. Clearing trading history leaves the menu in place, and its photos
    /// with it.
    /// </summary>
    private void WipeMedia()
    {
        try
        {
            if (Directory.Exists(_images.RootPath))
            {
                foreach (var folder in Directory.EnumerateDirectories(_images.RootPath))
                {
                    Directory.Delete(folder, recursive: true);
                }

                foreach (var file in Directory.EnumerateFiles(_images.RootPath))
                {
                    File.Delete(file);
                }
            }

            _media.EnsureFolders();
        }
        catch (IOException ex)
        {
            // The database is already reset and consistent. Orphaned image files are untidy, not
            // broken — nothing references them any more.
            _logger.LogWarning(ex, "Couldn't fully clear the media folder");
        }
    }

    /// <summary>
    /// Roles, the owner account, restaurant settings and the first business day. Idempotent, so
    /// this is also what puts an open day back after the trading tables are truncated.
    /// </summary>
    private async Task SeedAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();

        await DatabaseSeeder.SeedAsync(scope.ServiceProvider);
    }

    private async Task TerminateOtherConnectionsAsync(CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection")!;
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database;

        await using var connection = new NpgsqlConnection(connectionString);

        await connection.OpenAsync(ct);

        await using var command = new NpgsqlCommand(
            """
            SELECT pg_terminate_backend(pid)
            FROM pg_stat_activity
            WHERE datname = @db AND pid <> pg_backend_pid()
            """, connection);

        command.Parameters.AddWithValue("db", database ?? "");

        await command.ExecuteNonQueryAsync(ct);

        NpgsqlConnection.ClearAllPools();
    }
}
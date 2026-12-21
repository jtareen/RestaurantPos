using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Identity;

namespace RestaurantPos.Data;

/// <summary>
/// IMPORTANT: this context assumes UseSnakeCaseNamingConvention() is applied when the
/// options are built. Check constraints and index filters are written in raw SQL against
/// snake_case column names, so without the convention the migration will fail.
///
///     services.AddDbContextFactory&lt;AppDbContext&gt;(o =&gt; o
///         .UseNpgsql(connectionString)
///         .UseSnakeCaseNamingConvention());
/// </summary>
public class AppDbContext : IdentityDbContext<ApplicationUser>
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    // --- Table management ---
    public DbSet<Area> Areas => Set<Area>();
    public DbSet<DiningTable> DiningTables => Set<DiningTable>();
    public DbSet<AreaWaiter> AreaWaiters => Set<AreaWaiter>();
    public DbSet<DiningTableWaiter> DiningTableWaiters => Set<DiningTableWaiter>();

    // --- Menu ---
    public DbSet<MenuCategory> MenuCategories => Set<MenuCategory>();
    public DbSet<MenuItem> MenuItems => Set<MenuItem>();
    public DbSet<MenuItemVariant> MenuItemVariants => Set<MenuItemVariant>();
    public DbSet<Deal> Deals => Set<Deal>();
    public DbSet<DealItem> DealItems => Set<DealItem>();
    public DbSet<KitchenStation> KitchenStations => Set<KitchenStation>();

    // --- Ordering ---
    public DbSet<RestaurantSettings> Settings => Set<RestaurantSettings>();
    public DbSet<BusinessDay> BusinessDays => Set<BusinessDay>();
    public DbSet<CustomerOrder> Orders => Set<CustomerOrder>();
    public DbSet<OrderItem> OrderItems => Set<OrderItem>();
    public DbSet<OrderStage> OrderStages => Set<OrderStage>();

    // --- Inventory ---
    public DbSet<StorageLocation> StorageLocations => Set<StorageLocation>();
    public DbSet<InventoryCategory> InventoryCategories => Set<InventoryCategory>();
    public DbSet<InventoryItem> InventoryItems => Set<InventoryItem>();
    public DbSet<InventoryStock> StockLevels => Set<InventoryStock>();
    public DbSet<StockBatch> StockBatches => Set<StockBatch>();
    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<StockTransfer> StockTransfers => Set<StockTransfer>();
    public DbSet<RecipeLine> RecipeLines => Set<RecipeLine>();

    // --- Purchasing ---
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<Purchase> Purchases => Set<Purchase>();
    public DbSet<PurchaseLine> PurchaseLines => Set<PurchaseLine>();
    public DbSet<PurchaseReturn> PurchaseReturns => Set<PurchaseReturn>();
    public DbSet<PurchaseReturnLine> PurchaseReturnLines => Set<PurchaseReturnLine>();
    public DbSet<SupplierPayment> SupplierPayments => Set<SupplierPayment>();
    public DbSet<PaymentAllocation> PaymentAllocations => Set<PaymentAllocation>();
    public DbSet<SupplierLedgerEntry> SupplierLedgerEntries => Set<SupplierLedgerEntry>();
    public DbSet<DocumentCounter> DocumentCounters => Set<DocumentCounter>();

    // --- Expenses ---
    public DbSet<ExpenseCategory> ExpenseCategories => Set<ExpenseCategory>();
    public DbSet<Expense> Expenses => Set<Expense>();

    // --- Printing ---
    public DbSet<PrintingSettingsRecord> PrintingSettings => Set<PrintingSettingsRecord>();

    // --- Backup ---
    public DbSet<BackupSettingsRecord> BackupSettings => Set<BackupSettingsRecord>();
    public DbSet<BackupHistoryEntry> BackupHistory => Set<BackupHistoryEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);   // required - configures Identity tables

        b.Entity<ApplicationUser>(e =>
        {
            e.Property(x => x.DisplayName).IsRequired().HasMaxLength(100);
            e.Property(x => x.WaiterCode).HasMaxLength(20);
            e.Property(x => x.PinHash).HasMaxLength(255);
            e.Property(x => x.IsActive).IsRequired();

            // Nullable unique: Postgres permits many NULLs, so non-waiter accounts
            // simply leave it unset.
            e.HasIndex(x => x.WaiterCode).IsUnique().HasDatabaseName("ux_user_waiter_code");
        });

        b.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
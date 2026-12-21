using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using MudBlazor.Services;
using RestaurantPos.Data;
using RestaurantPos.Data.Identity;
using RestaurantPos.Data.Seeding;
using RestaurantPos.Web.Components;
using RestaurantPos.Web.Components.Account;
using RestaurantPos.Web.Endpoints;
using RestaurantPos.Web.Services;
using RestaurantPos.Web.Services.Backup;
using RestaurantPos.Web.Services.BusinessDays;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Dashboard;
using RestaurantPos.Web.Services.Deals;
using RestaurantPos.Web.Services.Expenses;
using RestaurantPos.Web.Services.Inventory;
using RestaurantPos.Web.Services.Licensing;
using RestaurantPos.Web.Services.Media;
using RestaurantPos.Web.Services.Menu;
using RestaurantPos.Web.Services.Notifications;
using RestaurantPos.Web.Services.Orders;
using RestaurantPos.Web.Services.Printing;
using RestaurantPos.Web.Services.Printing.Discovery;
using RestaurantPos.Web.Services.Printing.Transports;
using RestaurantPos.Web.Services.Purchasing;
using RestaurantPos.Web.Services.Reports;
using RestaurantPos.Web.Services.Settings;
using RestaurantPos.Web.Services.Tables;
using RestaurantPos.Web.Services.Users;


var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // A Windows service starts in System32. Without this, appsettings.json and wwwroot are
    // looked for there and the app starts with no configuration.
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null
});

// No-op when run from Visual Studio or a console; talks to the service manager when installed.
builder.Services.AddWindowsService(options => options.ServiceName = "RestaurantPos");

// On an installed machine, everything machine-specific lives in the data folder, outside
// Program Files: connection string, port, media and backup paths. The installer writes
// config\appsettings.Production.json there and passes the folder as --DataRoot. In development
// DataRoot is unset and nothing below applies.
var dataRoot = builder.Configuration["DataRoot"];

if (!string.IsNullOrWhiteSpace(dataRoot))
{
    builder.Configuration.AddJsonFile(
        Path.Combine(dataRoot, "config", "appsettings.Production.json"),
        optional: false,
        reloadOnChange: false);

    // The keys that sign login cookies. Kept with the data so waiters stay signed in across
    // restarts and updates, and so they are not tied to whichever account last ran the app.
    builder.Services.AddDataProtection()
        .SetApplicationName("RestaurantPos")
        .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataRoot, "keys")))
        .ProtectKeysWithDpapi(protectToLocalMachine: true);
}

// Licensing. The license file lives with the data, so updates, reinstalls and restores never
// touch it. In development it sits in the project folder (keep license/ out of git).
builder.Services.Configure<LicensingOptions>(options => options.FilePath = Path.Combine(
    dataRoot ?? builder.Environment.ContentRootPath, "license", "license.rplic"));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LicenseService>();
builder.Services.AddHostedService<LicenseMonitor>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddMudServices();

// Auth services
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<CurrentUser>();
builder.Services.AddScoped<AuthenticationStateProvider,
    IdentityRevalidatingAuthenticationStateProvider>();

// Media Management Services
builder.Services.Configure<ImageOptions>(builder.Configuration.GetSection("Images"));
builder.Services.AddSingleton<ImageStorageService>();
// One source per place image keys are stored. The company settings page will need its own,
// or the first sweep after the logo is uploaded deletes the logo.
builder.Services.AddScoped<IImageReferenceSource, MenuImageReferenceSource>();
builder.Services.AddScoped<MediaCleanupService>();

// Users services
builder.Services.AddScoped<UserAdminService>();
builder.Services.AddScoped<UserSearchService>();
builder.Services.AddScoped<WaiterPhotoStore>();
// Waiter photos are files of their own; without this the media sweep deletes them.
builder.Services.AddScoped<IImageReferenceSource, WaiterPhotoReferenceSource>();
// Singleton: the cookie check reads it on every request, and turning waiter sign-in off has to
// reach every circuit.
builder.Services.AddSingleton<WaiterSignInGate>();

builder.Services.AddScoped<UserPreferenceService>();

builder.Services.AddSingleton<OrderNotifier>();
builder.Services.AddSingleton<HeldCartStore>();

// Dashboard Service
builder.Services.AddScoped<DashboardService>();




builder.Services.AddSingleton<InventoryNotifier>();
builder.Services.AddScoped<NotificationService>();


// Reports
builder.Services.AddScoped<DailyReportService>();
builder.Services.AddScoped<ReportPrintService>();
builder.Services.AddScoped<InventoryReportService>();

// Settings Services
builder.Services.AddScoped<SettingsQueryService>();
builder.Services.AddScoped<SettingsAdminService>();
// Without this, the first media sweep after a logo is uploaded deletes the logo.
builder.Services.AddScoped<IImageReferenceSource, SettingsImageReferenceSource>();

// Table Management Services
builder.Services.AddScoped<AreaQueryService>();
builder.Services.AddScoped<TableQueryService>();
builder.Services.AddScoped<AreaAdminService>();
builder.Services.AddScoped<TableAdminService>();
builder.Services.AddScoped<TableSeriesAdminService>();
builder.Services.AddScoped<WaiterTableQueryService>();
// Swap for the real implementation when customer_order exists. Until then every
// "is this in use?" gate passes.
builder.Services.AddScoped<ILiveOrderProbe, LiveOrderProbe>();

// Menu Management Services
builder.Services.AddScoped<MenuQueryService>();
builder.Services.AddScoped<MenuCategoryAdminService>();
builder.Services.AddScoped<MenuItemAdminService>();
builder.Services.AddScoped<MenuVariantAdminService>();
builder.Services.AddScoped<DealQueryService>();
builder.Services.AddScoped<DealAdminService>();
builder.Services.AddScoped<RecipeAdminService>();
builder.Services.AddScoped<KitchenStationService>();
// New: only used to pick delete-confirmation wording. Swap when customer_order exists.
builder.Services.AddScoped<IOrderHistoryProbe, OrderHistoryProbe>();

// expense services
builder.Services.AddScoped<ExpenseQueryService>();
builder.Services.AddScoped<ExpenseAdminService>();
builder.Services.AddScoped<ExpenseSummaryService>();

// Ordering Module
builder.Services.AddScoped<OrderHistoryService>();
builder.Services.AddScoped<OrderStatusService>();
builder.Services.AddScoped<BusinessDayService>();
builder.Services.AddScoped<OrderQueryService>();
builder.Services.AddScoped<OrderAdminService>();
builder.Services.AddScoped<RecycleBinQueryService>();
builder.Services.AddScoped<RecycleBinAdminService>();
builder.Services.AddScoped<OrderPrintService>();
builder.Services.AddScoped<OrderStageService>();
builder.Services.AddScoped<WaiterPickMemory>();
builder.Services.AddScoped<SettlementQueryService>();
builder.Services.AddScoped<SettlementAdminService>();

// Inventory Module
builder.Services.AddScoped<StockService>();
builder.Services.AddScoped<SaleDeductionService>();
builder.Services.AddScoped<StorageLocationAdminService>();
builder.Services.AddScoped<InventoryCategoryAdminService>();
builder.Services.AddScoped<InventoryItemAdminService>();
builder.Services.AddScoped<InventoryQueryService>();

// Purchasing Module
builder.Services.AddScoped<SupplierLedgerService>();
builder.Services.AddScoped<SupplierAdminService>();
builder.Services.AddScoped<SupplierPaymentService>();
builder.Services.AddScoped<PurchaseService>();
builder.Services.AddScoped<PurchaseReturnService>();
builder.Services.AddScoped<PurchasingQueryService>();

// Printing Module

// appsettings is no longer the live source: it seeds the settings table on first run and keeps
// Fonts and Preview, which are deployment settings rather than anything the owner picks.
builder.Services.Configure<PrintingOptions>(
    builder.Configuration.GetSection(PrintingOptions.SectionName));

builder.Services.AddSingleton<PrintingSettingsStore>();
builder.Services.AddSingleton<IPrinterConfigProvider, StoredPrinterConfigProvider>();
builder.Services.AddSingleton<IPrintRasterizer, SkiaPrintRasterizer>();
builder.Services.AddSingleton<BillSheetPainter>();
builder.Services.AddSingleton<EscPosRenderer>();
builder.Services.AddSingleton<PrintPreviewRenderer>();

builder.Services.AddSingleton<IPrinterTransport, NetworkPrinterTransport>();
builder.Services.AddSingleton<IPrinterTransport, FilePrinterTransport>();

// Backup Module
builder.Services.Configure<BackupOptions>(
builder.Configuration.GetSection(BackupOptions.SectionName));

builder.Services.AddSingleton<PgToolRunner>();
builder.Services.AddSingleton<BackupSettingsStore>();
builder.Services.AddSingleton<BackupStoreFactory>();
builder.Services.AddSingleton<BackupService>();

builder.Services.AddSingleton<MaintenanceState>();
builder.Services.AddSingleton<IAppRestarter, AppRestarter>();
builder.Services.AddSingleton<CacheFlusher>();

builder.Services.AddScoped<ResetService>();

// Lets the backup namespace reload printing settings without depending on it.
builder.Services.AddSingleton(sp => new PrintingSettingsStoreReloader(
    ct => sp.GetRequiredService<PrintingSettingsStore>().ReloadAsync(ct)));

// Scoped, not singleton: it needs BusinessDayService, which needs the circuit's user.
// The one-restore-at-a-time gate inside it is static, so this is safe.
builder.Services.AddScoped<RestoreService>();

if (OperatingSystem.IsWindows())
{
    builder.Services.AddSingleton<IPrinterTransport, WindowsUsbPrinterTransport>();
}

builder.Services.AddSingleton<IReceiptPrinter, ReceiptPrinter>();

// Printer setup page. Discovery holds no state worth scoping; the setup service is per-circuit
// because it is only ever used by one open settings page.
builder.Services.AddSingleton<IPrinterDiscovery, PrinterDiscovery>();
builder.Services.AddScoped<PrinterSetupService>();

builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = IdentityConstants.ApplicationScheme;
    options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
})
    .AddIdentityCookies();

// After AddIdentityCookies, so it wraps Identity's own security-stamp check rather than losing it.
builder.Services.ConfigureApplicationCookie(WaiterSignInCookieCheck.Apply);

// How old a cookie's last stamp check may be before the next request checks it again. The
// 30-minute default let a reset or deactivated user keep working for half an hour. Keep it in
// step with RevalidationInterval in IdentityRevalidatingAuthenticationStateProvider, which
// covers open pages.
builder.Services.Configure<SecurityStampValidatorOptions>(
    options => options.ValidationInterval = TimeSpan.FromMinutes(1));

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

builder.Services.AddDbContextFactory<AppDbContext>(options => options
    .UseNpgsql(connectionString)
    .UseSnakeCaseNamingConvention());

builder.Services.AddScoped<AppDbContext>(sp =>
    sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

builder.Services.AddIdentityCore<ApplicationUser>(options =>
{
    options.SignIn.RequireConfirmedAccount = false;
    options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
    options.Lockout.MaxFailedAccessAttempts = 10;
})
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<AppDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();

// Replaces the stamp validator AddSignInManager registered, so the cookie check also refuses a
// deactivated account. Replace rather than add: the cookie resolves a single validator.
builder.Services.Replace(
    ServiceDescriptor.Scoped<ISecurityStampValidator, ActiveUserSecurityStampValidator>());

builder.Services.AddAuthorization(o =>
    o.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build());

var app = builder.Build();

// Set by the installer: migrate, seed, exit. Running this step on its own, while someone is
// watching the installer, turns a failed migration into an error message instead of a service
// that silently refuses to start.
var migrateOnly = app.Configuration.GetValue<bool>("MigrateOnly");

using (var scope = app.Services.CreateScope())
{
    // Development: migrate only when asked (dotnet run -- --migrate).
    //
    // Installed: the installer's config sets AutoMigrate=true. A migration is only ever pending
    // right after an update, which the installer has already applied with --MigrateOnly, or
    // right after restoring an older backup, where bringing the schema forward on the restart
    // is exactly what has to happen.
    var shouldMigrate = migrateOnly
        || args.Contains("--migrate")
        || app.Configuration.GetValue<bool>("Database:AutoMigrate");

    if (shouldMigrate)
    {
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<AppDbContext>>()
            .CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    // Roles, owner account, restaurant settings, first business day.
    // Idempotent: a no-op once these exist.
    await DatabaseSeeder.SeedAsync(scope.ServiceProvider);
}

if (migrateOnly)
{
    app.Logger.LogInformation("Database is up to date.");
    return 0;
}

// After migrations: the clock check reads the business_day table.
await app.Services.GetRequiredService<LicenseService>().InitializeAsync();

// Printing settings into memory, after the migration that creates the table. Every ticket reads
// this cache, so it is loaded once here rather than hit the database on the print path.
try
{
    await app.Services.GetRequiredService<PrintingSettingsStore>().ReloadAsync();
}
catch (Exception ex)
{
    // Most likely the migration has not been run yet on this box. appsettings still applies, so
    // the app prints — it just cannot save changes from the settings page until the table exists.
    app.Services.GetRequiredService<ILogger<Program>>()
        .LogError(ex, "Couldn't load printing settings; falling back to appsettings");
}

try
{
    await app.Services.GetRequiredService<BackupSettingsStore>().ReloadAsync();
}
catch (Exception ex)
{
    app.Services.GetRequiredService<ILogger<Program>>()
        .LogError(ex, "Couldn't load backup settings");
}

// Defaults to allowing waiters if this fails, which is how every restaurant runs until the owner
// turns it off.
try
{
    await app.Services.GetRequiredService<WaiterSignInGate>().ReloadAsync();
}
catch (Exception ex)
{
    app.Services.GetRequiredService<ILogger<Program>>()
        .LogError(ex, "Couldn't load the waiter sign-in setting");
}

// Startup work, not middleware: create the media folders before anything can upload into them.
var images = app.Services.GetRequiredService<IOptions<ImageOptions>>().Value;
app.Services.GetRequiredService<ImageStorageService>().EnsureFolders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

// The installed app serves plain HTTP on the restaurant LAN, so there is no HTTPS port to
// redirect to (and HSTS would be ignored over HTTP anyway). Development keeps the redirect.
if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

// Uploaded images, served from outside the app directory so publishing cannot wipe them.
//
// Placed after the exception handler and HTTPS redirect so media requests get both, and before
// UseAuthentication because this middleware short-circuits: /media never reaches the auth
// pipeline, which is what keeps the FallbackPolicy from 302'ing image requests to the login
// page. The trade-off is that these URLs are public — fine for dish photos, so keep everything
// else out of that folder.
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(images.RootPath),
    RequestPath = images.RequestPath,
    // Filenames are a hash of their own contents, so a given URL can never change.
    OnPrepareResponse = ctx =>
        ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable"
});

app.UseMiddleware<MaintenanceMiddleware>();

app.UseAuthentication();
app.UseAuthorization();

app.UseAntiforgery();

// FallbackPolicy applies to endpoints, and MapStaticAssets registers endpoints.
// Without AllowAnonymous, every css/js/font request from a signed-out browser
// is 302'd to /Account/Login and comes back as text/html.
app.MapStaticAssets().AllowAnonymous();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.MapLogoutEndpoint();
app.MapAccountEndpoints();
app.MapBackupEndpoints();

app.Run();

return 0;

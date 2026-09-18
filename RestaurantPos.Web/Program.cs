using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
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


var builder = WebApplication.CreateBuilder(args);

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

builder.Services.AddScoped<UserPreferenceService>();

builder.Services.AddSingleton<OrderNotifier>();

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
builder.Services.AddScoped<OrderPrintService>();
builder.Services.AddScoped<OrderStageService>();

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

builder.Services.AddAuthorization(o =>
    o.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build());

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    // Migrate only when explicitly asked. On a LAN box that reboots unexpectedly, a
    // schema change should not apply itself while the owner is mid-service.
    //   dotnet run -- --migrate     (or set Database:AutoMigrate=true)
    var shouldMigrate = args.Contains("--migrate")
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

// Startup work, not middleware: create the media folders before anything can upload into them.
var images = app.Services.GetRequiredService<IOptions<ImageOptions>>().Value;
app.Services.GetRequiredService<ImageStorageService>().EnsureFolders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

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
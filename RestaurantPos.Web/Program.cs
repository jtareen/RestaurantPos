using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;
using RestaurantPos.Data;
using RestaurantPos.Data.Identity;
using RestaurantPos.Data.Seeding;
using RestaurantPos.Web.Components;
using RestaurantPos.Web.Components.Account;
using RestaurantPos.Web.Services;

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

// users services
builder.Services.AddScoped<UserAdminService>();
builder.Services.AddScoped<UserSearchService>();


builder.Services.AddSingleton<OrderNotifier>();

// Table Management Services
builder.Services.AddScoped<AreaQueryService>();
builder.Services.AddScoped<TableQueryService>();
builder.Services.AddScoped<AreaAdminService>();
builder.Services.AddScoped<TableAdminService>();
// Swap for the real implementation when customer_order exists. Until then every
// "is this in use?" gate passes.
builder.Services.AddScoped<ILiveOrderProbe, NoLiveOrderProbe>();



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

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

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

app.Run();
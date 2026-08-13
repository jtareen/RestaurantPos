using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;
using RestaurantPos.Data;
using RestaurantPos.Data.Identity;
using RestaurantPos.Web.Components;
using RestaurantPos.Web.Components.Account;
using RestaurantPos.Web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddMudServices();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddSingleton<OrderNotifier>();
builder.Services.AddScoped<UserAdminService>();
builder.Services.AddScoped<UserSearchService>();
builder.Services.AddScoped<CurrentUser>();
builder.Services.AddScoped<AuthenticationStateProvider,
    IdentityRevalidatingAuthenticationStateProvider>();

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

builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityNoOpEmailSender>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var sp = scope.ServiceProvider;

    await using (var db = await sp.GetRequiredService<IDbContextFactory<AppDbContext>>()
                                  .CreateDbContextAsync())
    {
        await db.Database.MigrateAsync();
    }

    var roles = sp.GetRequiredService<RoleManager<IdentityRole>>();
    foreach (var r in new[] { "Owner", "Waiter" })
        if (!await roles.RoleExistsAsync(r))
            await roles.CreateAsync(new IdentityRole(r));

    var users = sp.GetRequiredService<UserManager<ApplicationUser>>();
    if (await users.FindByNameAsync("owner") is null)
    {
        var owner = new ApplicationUser
        {
            UserName = "owner@localhost",
            Email = "owner@localhost",
            EmailConfirmed = true,
            DisplayName = "Owner"
        };
        await users.CreateAsync(owner, "ChangeMe123!");
        await users.AddToRoleAsync(owner, "Owner");
    }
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

app.MapAdditionalIdentityEndpoints();
app.MapLogoutEndpoint();
app.MapAccountEndpoints();

app.Run();
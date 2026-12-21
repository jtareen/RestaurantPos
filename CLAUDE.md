# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A restaurant point-of-sale system: Blazor Server (.NET 10, interactive server render mode) + MudBlazor UI, PostgreSQL 18 via EF Core (Npgsql). It is installed on a single counter PC at each restaurant as two Windows services (app + bundled PostgreSQL) and served over plain HTTP on the restaurant LAN; waiters use it from phones/tablets on the same network. Owners use the full back office; waiters take orders.

It is live at paying restaurants: real orders, real money, real data. Treat every change accordingly.

## Rules that override everything else

1. **Stay inside the feature you were given.** Do only what the current task asks. No refactoring, renaming, reformatting, "cleanup", dependency upgrades or improvements to code the task does not need. If you notice a bug or a better approach outside the task, mention it at the end of your reply. Do not fix it.
2. **Don't change what already exists unless the feature requires it.** Prefer adding new files, methods and components over editing existing ones. When an existing file must change, make the smallest change that works and leave everything around it exactly as it was: same names, order, formatting and comments. Never remove or alter existing behaviour as a side effect.
3. **Copy existing patterns; don't invent new ones.** Before writing anything, find the closest existing example (a similar page, dialog, service, entity, configuration or migration) and follow its structure, naming, folder, styling, error handling and comment style. If no existing pattern fits, ask before choosing one.

## How to work

- **Plan before coding.** Start every task with a plan: what you will add, which existing files you will change and why, and any database change. Wait for approval before writing code.
- **Ask before going outside the plan.** If the work turns out to need a file or change that isn't in the approved plan, stop and ask.
- **Ask instead of assuming** when a requirement is ambiguous, especially anything about money, stock, orders, permissions or the business day.
- **Finish properly.** `dotnet build RestaurantPos.slnx` must succeed with no new warnings. Then list every file you added or changed, with one line each on why, and say what to test by hand in the app.
- **No git commands that change history or the remote:** no commit, push, merge, rebase, reset, stash, tag or branch switching. The developer does all git work. `git status`, `git diff` and `git log` are fine.
- **Off-limits unless the task explicitly says so:** `installer/`, `Services/Licensing/`, `Services/Backup/`, `LicensePublicKey.cs`, and the Windows-service / `--DataRoot` setup in `Program.cs`.

## Commands

```powershell
dotnet build RestaurantPos.slnx
dotnet run --project RestaurantPos.Web                  # dev; listens on http://0.0.0.0:5157 (https profile adds :7272)
dotnet run --project RestaurantPos.Web -- --migrate     # dev only migrates when asked
dotnet test RestaurantPos.slnx                          # what installer/build.ps1 runs (Release)

# Migrations (DbContext lives in Data, startup project is Web)
dotnet ef migrations add <Name> --project RestaurantPos.Data --startup-project RestaurantPos.Web

# Client installer (needs Inno Setup 6 and installer\prepare-vendor.ps1 run once)
cd installer; .\build.ps1 -Version 1.0.1 [-SkipTests]
```

The dev connection string (`ConnectionStrings:DefaultConnection`) is not in appsettings; it comes from user secrets. `RestaurantPos.Tests` currently contains only build output (no `.csproj`) and is not in the solution, so `dotnet test` runs nothing yet. Don't create a test project unless asked.

## Projects

- **RestaurantPos.Data**: `AppDbContext` (extends `IdentityDbContext<ApplicationUser>`), entities, `IEntityTypeConfiguration` classes in `Configurations/` (one file per module), migrations, `DatabaseSeeder`. Roles are just `Owner` and `Waiter` (`Identity/Roles.cs`).
- **RestaurantPos.Domain**: empty placeholder. Don't put new code here.
- **RestaurantPos.Web**: everything else: `Services/<Module>/` (business logic), `Components/Features/<Module>/` (pages), `Components/Common/` (shared form/display components), `Endpoints/` (minimal-API endpoints for account and backup file transfer).

## Architecture and conventions

**Database**
- `UseSnakeCaseNamingConvention()` is mandatory: check constraints and filtered indexes are raw SQL against snake_case columns.
- Enums are stored as snake_case varchar via `SnakeCaseEnumConverter` (not native PG enums), so adding a value means editing a check constraint.
- Money is stored as integer paisa (`...Paisa` fields), never `decimal` or `double`; see `Components/Common/Money.cs` for display.
- Times are stored in UTC (`...AtUtc`); the business date is local, as in `BusinessDayService`.

**Migrations**
- **Never edit or delete an existing migration.** Shipped migrations are already applied to restaurant databases. Every schema change goes in a new migration; show it for review.
- Every update runs migrations on real restaurant data (installer runs `--MigrateOnly=true`), so keep them additive. Assume every table already has rows: a new required column needs a default or a data step that works on existing data.
- New entities are configured in the matching module's file in `Configurations/`, in the same style.
- Seed data goes in `DatabaseSeeder` and must be idempotent, like the existing steps.
- New settings and features default to the current behaviour, so an existing restaurant notices nothing after an update until the owner turns them on.

**Services**
- Split per module into `*QueryService` (reads) and `*AdminService` (writes). Lifecycle/validation gates belong in the admin service, not the page. Permission and license checks are enforced in services; hiding something in the UI is never the only check.
- Services take `IDbContextFactory<AppDbContext>` and create a short-lived context per call (`await using var db = await factory.CreateDbContextAsync(ct)`), which is required for Blazor Server circuits.
- Writes return `OperationResult` (shaped like `IdentityResult`, with error `Code`s that pages route onto form fields). Unique constraints are pre-checked, then `db.SaveMappedAsync(logger, constraintMap)` maps a racing unique violation's constraint name back onto the same error code.
- All services are registered by hand in `Program.cs`, in their module's block. Anything holding cross-circuit state is a singleton (notifiers, printing/backup settings stores, `MaintenanceState`); anything needing the current user is scoped (`CurrentUser`, `BusinessDayService`, `RestoreService`).

**Real-time updates**: `OrderNotifier` and `InventoryNotifier` are singletons with C# events; that is how one circuit (a waiter's phone) reaches another (the owner's board) without a separate SignalR hub. Subscribers must unsubscribe in `Dispose` and marshal through `InvokeAsync`.

**Business day**: exactly one `BusinessDay` is always open (day 1 is seeded; rollover closes and opens in one transaction). Orders belong to the open day and reports filter by business day, not calendar date. Never write code that can leave zero or two open days.

**Orders → kitchen → stock**: printing a KOT stamps the order lines; afterwards `SaleDeductionService` turns stamped lines into stock movements via recipes in its own transaction. Deduction failures are logged and never block a ticket. Waiters cannot cancel orders or void items once the KOT has printed.

**Auth**: a fallback policy requires an authenticated user everywhere; pages declare `@attribute [Authorize(Roles = "Owner")]` (most) or `"Owner,Waiter"`. Waiters sign in with a PIN (`PinLogin.razor`) and go straight to `/order`. Static assets are `AllowAnonymous()`; `/media` (uploaded images, content-hashed filenames) is served before the auth middleware and is public.

**Printing**: ESC/POS rendering to network, Windows USB, or file transports. Text (including Urdu, Noto Nastaliq) is rasterised with SkiaSharp/HarfBuzz. Printer settings live in the database, cached in `PrintingSettingsStore`; appsettings `Printing` only seeds them on first run (plus fonts/preview config). Default dev printers write tickets to files under `C:\RestaurantPos\`.

**Media**: each place that stores image keys needs an `IImageReferenceSource`, or `MediaCleanupService` will delete images it thinks are unreferenced.

**Backup/restore/maintenance**: `.rpbak` backups via `pg_dump`/`pg_restore` (`PgToolRunner`). During restore/reset, `MaintenanceState` + `MaintenanceMiddleware` + `MaintenanceOverlay` lock out users, and the app restarts afterwards because in-memory caches no longer match the database.

**Licensing**: `LicenseService` reads a signed `license/license.rplic` (in the project folder in dev; keep it out of git). A build is refused by licenses whose update period ended before the build date (`BuildDateUtc` assembly metadata).

**Comments**: explain *why*, not what, and sit above the code they explain, matching the existing style. Don't add comments to code you didn't write. Nullable reference types are on.

## UI and design

Every new page or dialog must look as if it had always been part of the app.

- Build from `Components/Common/` first: `Dialogs/` (`AppDialog`, `ConfirmDialog`), `Display/` (`TablePanel`, `EmptyState`, `StatusBadge`, `StatCard`, ...), `Forms/` (`FormInput`, `FormSelect`, `SearchSelect`, `QuantityStepper`, `EnterSubmit`, ...). Use MudBlazor where the app already does. Don't recreate what a shared component already does.
- Before building a page or dialog, open the most similar existing one and match its layout, spacing, typography, buttons, icons, colours, empty state, loading state and error display.
- Styles go in the component's scoped `.razor.css`, reusing existing classes and colours. No new colours, fonts or global CSS unless nothing existing fits, and ask first in that case.
- No new UI libraries, icon sets, fonts or JavaScript packages. A small component-scoped `.razor.js` is fine where existing components use the same pattern.
- Pages must work on a tablet as well as the counter PC, like the existing ones.
- User-facing text is short, plain English, in the tone of existing messages.

## Dependencies

No new NuGet packages without asking first. Never add a package that needs a commercial licence (this is why ImageSharp was removed in favour of SkiaSharp).

## Installed deployment

When `--DataRoot` is set (by the installer), `Program.cs` loads `<DataRoot>\config\appsettings.Production.json`, persists data-protection keys under `<DataRoot>\keys`, and disables HTTPS redirection. Program files (`C:\Program Files\Quetech\RestaurantPos`) are replaced on every update; data (`C:\ProgramData\Quetech\RestaurantPos`) is never touched. Never change `AppId` in `installer/RestaurantPos.iss` (it is how updates find an existing install), and stay on PostgreSQL 18. See `installer/README.md` for the update/rollback procedure.

## Branching (context only; the developer does all git work)

- `main` is the shared product; `release/1.2` is the next shared release. Feature branches come from `release/1.2` and their PRs target it.
- `client/<name>` branches hold only client-specific work.
- Everything a feature adds must work for every restaurant, with settings wherever clients differ. Never hard-code one client's behaviour into shared code.
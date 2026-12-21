using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Common;
using RestaurantPos.Web.Services.Media;
using RestaurantPos.Web.Services.Users;

namespace RestaurantPos.Web.Services.Settings;

/// <summary>
/// Writes to the single settings row. Two operations rather than one, because the halves behave
/// differently: identity is not snapshotted and so rewrites every reprint including old bills,
/// while charges are snapshotted and so only reach future orders.
/// </summary>
public sealed class SettingsAdminService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    WaiterSignInGate waiterSignIn)
{
    /// <summary>
    /// Receipt header. Changing the phone number updates every reprint, past bills included —
    /// intended, since a reprint should carry current contact details.
    /// </summary>
    public async Task<OperationResult> UpdateIdentityAsync(
        string restaurantName,
        string? address,
        string? phone,
        string? logoPath,
        CancellationToken ct = default)
    {
        var name = (restaurantName ?? "").Trim();
        var trimmedAddress = Clean(address);
        var trimmedPhone = Clean(phone);
        var logo = Clean(logoPath);

        if (name.Length == 0)
        {
            return OperationResult.Fail("NameRequired", "Enter the restaurant's name.");
        }

        if (name.Length > 120)
        {
            return OperationResult.Fail("NameRequired", "Name must be 120 characters or fewer.");
        }

        if (trimmedAddress is { Length: > 300 })
        {
            return OperationResult.Fail("AddressTooLong", "Address must be 300 characters or fewer.");
        }

        if (trimmedPhone is { Length: > 30 })
        {
            return OperationResult.Fail("PhoneTooLong", "Phone must be 30 characters or fewer.");
        }

        // The key round-trips through the browser like any other form value.
        if (logo is not null && !ImageStorageService.IsValidKey(logo))
        {
            return OperationResult.Fail("InvalidImage", "That logo reference isn't valid. Upload it again.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var settings = await LoadAsync(db, ct);
        if (settings is null) return Missing;

        settings.RestaurantName = name;
        settings.Address = trimmedAddress;
        settings.Phone = trimmedPhone;
        // Reference only. The previous file is left for MediaCleanupService.
        settings.LogoPath = logo;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }

    /// <summary>
    /// Service charge and tax. Affects future orders only — live and completed orders keep the
    /// values they snapshotted.
    /// </summary>
    public async Task<OperationResult> UpdateChargesAsync(
        ChargeType serviceChargeType,
        decimal? serviceChargeRate,
        int? serviceChargeAmountPaisa,
        ChargeType taxType,
        decimal? taxRate,
        int? taxAmountPaisa,
        CancellationToken ct = default)
    {
        var service = Normalise(serviceChargeType, serviceChargeRate, serviceChargeAmountPaisa, "ServiceCharge");
        if (service.Error is not null) return service.Error;

        var tax = Normalise(taxType, taxRate, taxAmountPaisa, "Tax");
        if (tax.Error is not null) return tax.Error;

        await using var db = await factory.CreateDbContextAsync(ct);

        var settings = await LoadAsync(db, ct);
        if (settings is null) return Missing;

        settings.ServiceChargeType = serviceChargeType;
        settings.ServiceChargeRate = service.Rate;
        settings.ServiceChargeAmountPaisa = service.AmountPaisa;

        settings.TaxType = taxType;
        settings.TaxRate = tax.Rate;
        settings.TaxAmountPaisa = tax.AmountPaisa;

        settings.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }

    /// <summary>
    /// Whether waiters may sign in with their PIN. Turning it off also signs out every waiter
    /// who is signed in now, rather than at their next revalidation. Owner only.
    /// </summary>
    public async Task<OperationResult> SetWaitersCanSignInAsync(
        bool waitersCanSignIn, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can change this.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var settings = await LoadAsync(db, ct);
        if (settings is null) return Missing;

        settings.WaitersCanSignIn = waitersCanSignIn;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        // After the save, so the in-memory switch never says off while the row still says on.
        waiterSignIn.Set(waitersCanSignIn);

        return OperationResult.Success;
    }

    /// <summary>
    /// Whether taking payment prints the final receipt. Read by OrderStatusService on every
    /// payment, so it takes effect on the next one. Owner only.
    /// </summary>
    public async Task<OperationResult> SetReceiptPrintModeAsync(
        ReceiptPrintMode mode, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can change this.");
        }

        // The value round-trips through the browser; an undefined one would trip the check
        // constraint and surface as an unhandled database error instead of a message.
        if (!Enum.IsDefined(mode))
        {
            return OperationResult.Fail("InvalidReceiptPrintMode", "Choose one of the options.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var settings = await LoadAsync(db, ct);
        if (settings is null) return Missing;

        settings.ReceiptPrintMode = mode;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }

    /// <summary>
    /// Whether sending a new order asks which waiter is serving it. Read by the order pages and
    /// services at the moment of sending, so it takes effect on the next order. Owner only.
    /// </summary>
    public async Task<OperationResult> SetAssignWaiterToOrdersAsync(
        bool assignWaiterToOrders, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can change this.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var settings = await LoadAsync(db, ct);
        if (settings is null) return Missing;

        settings.AssignWaiterToOrders = assignWaiterToOrders;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }

    /// <summary>
    /// Whether the waiter picker offers only the waiters assigned to the order's table or area.
    /// Read at the moment of sending, so it takes effect on the next order. Owner only.
    /// </summary>
    public async Task<OperationResult> SetShowOnlyTableWaitersAsync(
        bool showOnlyTableWaiters, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can change this.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var settings = await LoadAsync(db, ct);
        if (settings is null) return Missing;

        settings.ShowOnlyTableWaiters = showOnlyTableWaiters;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }

    /// <summary>
    /// Tables or Counter. Read by the order pages when they open and by order creation, so it
    /// takes effect on the next order. Owner only. Live orders are left as they are either way.
    /// </summary>
    public async Task<OperationResult> SetServiceModeAsync(
        ServiceMode mode, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();

        if (userId is null || !isOwner)
        {
            return OperationResult.Fail("Forbidden", "Only the owner can change this.");
        }

        // Same reason as the receipt print mode: an undefined value would reach the check
        // constraint as a database error instead of a message.
        if (!Enum.IsDefined(mode))
        {
            return OperationResult.Fail("InvalidServiceMode", "Choose one of the options.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        var settings = await LoadAsync(db, ct);
        if (settings is null) return Missing;

        settings.ServiceMode = mode;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return OperationResult.Success;
    }

    // ---- helpers ----

    private static OperationResult Missing =>
        OperationResult.Fail("SettingsMissing", "The settings row is missing. Reseed the database.");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Task<RestaurantSettings?> LoadAsync(AppDbContext db, CancellationToken ct) =>
        db.Set<RestaurantSettings>().FirstOrDefaultAsync(s => s.Id == 1, ct);

    private readonly record struct ChargeShape(decimal? Rate, int? AmountPaisa, OperationResult? Error);

    /// <summary>
    /// Forces the pair into the shape ck_service_charge_shape and ck_tax_shape demand: exactly
    /// one column populated for percent and amount, both null for none.
    ///
    /// Returning the nulls rather than trusting the caller is the point. Switching from percent
    /// to amount while the old rate is still in the row is a check-constraint violation, and the
    /// page cannot be relied on to clear a field the user never saw.
    /// </summary>
    private static ChargeShape Normalise(ChargeType type, decimal? rate, int? amountPaisa, string prefix) =>
        type switch
        {
            ChargeType.Percent when rate is null =>
                new ChargeShape(null, null, OperationResult.Fail($"{prefix}RateRequired", "Enter a percentage.")),

            ChargeType.Percent when rate < 0 || rate > 100 =>
                new ChargeShape(null, null, OperationResult.Fail($"{prefix}RateRequired", "Percentage must be between 0 and 100.")),

            // Rounded rather than rejected: the column is decimal(5,2), and someone typing 12.345
            // means 12.35 — not an error worth showing.
            ChargeType.Percent =>
                new ChargeShape(Math.Round(rate!.Value, 2, MidpointRounding.AwayFromZero), null, null),

            ChargeType.Amount when amountPaisa is null =>
                new ChargeShape(null, null, OperationResult.Fail($"{prefix}AmountRequired", "Enter an amount.")),

            ChargeType.Amount when amountPaisa < 0 =>
                new ChargeShape(null, null, OperationResult.Fail($"{prefix}AmountRequired", "Amount must be zero or more.")),

            ChargeType.Amount =>
                new ChargeShape(null, amountPaisa, null),

            // None: both columns cleared.
            _ => new ChargeShape(null, null, null)
        };
}
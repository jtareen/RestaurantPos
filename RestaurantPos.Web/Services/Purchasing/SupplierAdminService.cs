using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Web.Services.Common;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>
/// All writes to <c>supplier</c>.
///
/// Nothing about a supplier is ever snapshotted onto a document, so every field stays editable
/// for life — renaming "Ali Traders" to "Ali Brothers Traders" rewrites nothing and needs no
/// warning. The only gated operations are the two deletes, and the opening balance, which stops
/// being editable the moment a real bill or payment lands.
/// </summary>
public sealed class SupplierAdminService(
    IDbContextFactory<AppDbContext> factory,
    CurrentUser currentUser,
    SupplierLedgerService ledger,
    ILogger<SupplierAdminService> logger)
{
    private const int MaxNameLength = 120;

    private static readonly Dictionary<string, OperationError> Constraints = new()
    {
        ["ux_supplier_name"] =
            new OperationError("DuplicateName", "A supplier with that name already exists.")
    };

    /// <summary>
    /// Creates the supplier and, if one was given, its opening balance — in one transaction, so
    /// a supplier never exists for a moment showing a zero balance he does not have.
    /// </summary>
    /// <param name="openingBalancePaisa">
    /// Signed. Positive means the restaurant owes them; negative means it is in advance.
    /// Zero writes no ledger row at all.
    /// </param>
    public async Task<(OperationResult Result, int SupplierId)> CreateAsync(
        string name,
        string? contactPerson = null,
        string? phone = null,
        string? address = null,
        int? creditDays = null,
        string? notes = null,
        int openingBalancePaisa = 0,
        DateOnly? openingDate = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return (OwnerOnly, 0);

        var clean = (name ?? "").Trim();

        var invalid = Validate(clean, creditDays);
        if (invalid is not null) return (invalid, 0);

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (await NameTakenAsync(db, clean, excludeId: null, ct))
        {
            return (DuplicateName(clean), 0);
        }

        var supplier = new Supplier
        {
            Name = clean,
            ContactPerson = Clean(contactPerson),
            Phone = Clean(phone),
            Address = Clean(address),
            CreditDays = creditDays,
            Notes = Clean(notes),
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        };

        db.Set<Supplier>().Add(supplier);

        var saved = await db.SaveMappedAsync(logger, Constraints, ct);
        if (!saved.Succeeded) return (saved, 0);

        if (openingBalancePaisa != 0)
        {
            var (result, _) = await ledger.WriteAsync(db, new LedgerEntry(
                supplier.Id,
                openingDate ?? DateOnly.FromDateTime(DateTime.Now),
                Data.Enums.SupplierLedgerEntryType.Opening,
                openingBalancePaisa)
            {
                Notes = "Opening balance"
            }, userId, ct);

            if (!result.Succeeded) return (result, 0);
        }

        await tx.CommitAsync(ct);
        return (OperationResult.Success, supplier.Id);
    }

    /// <summary>
    /// Every field, always. The opening balance is not here — it has its own rule and lives on
    /// <see cref="SupplierLedgerService.SetOpeningBalanceAsync"/>.
    /// </summary>
    public async Task<OperationResult> UpdateAsync(
        int id,
        string name,
        string? contactPerson = null,
        string? phone = null,
        string? address = null,
        int? creditDays = null,
        string? notes = null,
        CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        var clean = (name ?? "").Trim();

        var invalid = Validate(clean, creditDays);
        if (invalid is not null) return invalid;

        await using var db = await factory.CreateDbContextAsync(ct);

        var supplier = await db.Set<Supplier>().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (supplier is null) return NotFound;

        if (await NameTakenAsync(db, clean, excludeId: id, ct)) return DuplicateName(clean);

        supplier.Name = clean;
        supplier.ContactPerson = Clean(contactPerson);
        supplier.Phone = Clean(phone);
        supplier.Address = Clean(address);
        supplier.CreditDays = creditDays;
        supplier.Notes = Clean(notes);
        supplier.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Soft delete: hides them from the pickers on new purchases and payments while leaving the
    /// statement and every past bill open.
    ///
    /// Deliberately allowed with a balance outstanding — a supplier you have stopped buying from
    /// is exactly the one you still owe money to. The caller is responsible for showing that
    /// balance in the confirmation, because hiding a supplier must never look like clearing a
    /// debt. <see cref="SupplierLedgerService.BalanceAsync"/> is what the dialog should read.
    /// </summary>
    public async Task<OperationResult> SetActiveAsync(
        int id, bool active, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var supplier = await db.Set<Supplier>().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (supplier is null) return NotFound;
        if (supplier.IsActive == active) return OperationResult.Success;

        if (!active)
        {
            // A preferred supplier that no longer appears in any picker would leave the reorder
            // button pointing at nothing, so clear those references rather than leave them.
            await db.Set<InventoryItem>()
                .Where(i => i.PreferredSupplierId == id)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.PreferredSupplierId, (int?)null), ct);
        }

        supplier.IsActive = active;
        supplier.UpdatedAtUtc = DateTime.UtcNow;

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    /// <summary>
    /// Hard delete, allowed only while the supplier has no ledger entries at all — created by
    /// mistake and never used.
    ///
    /// Checked here rather than letting the FK Restrict throw, so the Owner sees what is holding
    /// it: "3 bills and 2 payments" is actionable, "23503: update or delete violates foreign key
    /// constraint" is not.
    /// </summary>
    public async Task<OperationResult> DeleteAsync(int id, CancellationToken ct = default)
    {
        var (userId, isOwner) = await currentUser.GetAsync();
        if (userId is null || !isOwner) return OwnerOnly;

        await using var db = await factory.CreateDbContextAsync(ct);

        var supplier = await db.Set<Supplier>().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (supplier is null) return OperationResult.Success;   // already gone

        var purchases = await db.Set<Purchase>().AsNoTracking().CountAsync(p => p.SupplierId == id, ct);
        var payments = await db.Set<SupplierPayment>().AsNoTracking().CountAsync(p => p.SupplierId == id, ct);

        if (purchases > 0 || payments > 0)
        {
            return OperationResult.Fail("SupplierInUse", $"{Held(purchases, payments)} Deactivate them instead.");
        }

        // An opening balance on its own still counts as history: it is what the Owner said they
        // owed on day one, and deleting the supplier would delete that record silently.
        var hasLedger = await db.Set<SupplierLedgerEntry>().AsNoTracking()
            .AnyAsync(e => e.SupplierId == id, ct);

        if (hasLedger)
        {
            return OperationResult.Fail(
                "SupplierInUse",
                "This supplier has an opening balance on their account. Deactivate them instead.");
        }

        await db.Set<InventoryItem>()
            .Where(i => i.PreferredSupplierId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.PreferredSupplierId, (int?)null), ct);

        db.Set<Supplier>().Remove(supplier);

        return await db.SaveMappedAsync(logger, Constraints, ct);
    }

    // ---- helpers ----

    private static string Held(int purchases, int payments)
    {
        var parts = new List<string>(2);

        if (purchases > 0) parts.Add($"{purchases} bill{(purchases == 1 ? "" : "s")}");
        if (payments > 0) parts.Add($"{payments} payment{(payments == 1 ? "" : "s")}");

        return $"This supplier has {string.Join(" and ", parts)}.";
    }

    private static OperationResult? Validate(string name, int? creditDays)
    {
        if (name.Length == 0) return OperationResult.Fail("NameRequired", "Enter a name.");

        if (name.Length > MaxNameLength)
        {
            return OperationResult.Fail(
                "NameRequired", $"Name must be {MaxNameLength} characters or fewer.");
        }

        return creditDays is < 0
            ? OperationResult.Fail("BadCreditDays", "Credit days can't be negative.")
            : null;
    }

    private static async Task<bool> NameTakenAsync(
        AppDbContext db, string name, int? excludeId, CancellationToken ct)
    {
        var lowered = name.ToLower();

        return await db.Set<Supplier>().AsNoTracking()
            .AnyAsync(s => s.Name.ToLower() == lowered && (excludeId == null || s.Id != excludeId), ct);
    }

    private static OperationResult NotFound =>
        OperationResult.Fail("SupplierNotFound", "That supplier no longer exists. Refresh the page.");

    private static OperationResult DuplicateName(string name) =>
        OperationResult.Fail("DuplicateName", $"There's already a supplier called {name}.");

    private static OperationResult OwnerOnly =>
        OperationResult.Fail("Forbidden", "Only the owner can manage suppliers.");

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
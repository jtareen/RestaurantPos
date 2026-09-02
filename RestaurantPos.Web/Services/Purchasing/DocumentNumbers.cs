using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;

namespace RestaurantPos.Web.Services.Purchasing;

/// <summary>
/// Human-readable document numbers: PUR-000123, PRT-000045, PAY-000210.
///
/// Takes the row lock with <c>UPDATE ... RETURNING</c>, never <c>MAX(...) + 1</c> — the same
/// idiom <c>BusinessDay.NextOrderNum</c> uses, for the same reason. Two writers reading the same
/// max both hand out the same number and the unique index rejects the second one, which surfaces
/// to the Owner as a failed save he did nothing wrong to cause.
///
/// Called inside the document's own transaction, so a rollback un-numbers the document and the
/// sequence has no gaps. That matters more here than it does for orders: the Owner will one day
/// go looking for bill 47, and "there isn't one, it rolled back in March" is not an answer.
///
/// Static, like <c>OrderTotals</c> and <c>Money</c> — no state, nothing to register.
/// </summary>
public static class DocumentNumbers
{
    private const string PurchasePrefix = "PUR";
    private const string ReturnPrefix = "PRT";
    private const string PaymentPrefix = "PAY";

    public static Task<string> NextPurchaseNoAsync(AppDbContext db, CancellationToken ct = default) =>
        NextAsync(db, DocumentCounter.Purchase, PurchasePrefix, ct);

    public static Task<string> NextReturnNoAsync(AppDbContext db, CancellationToken ct = default) =>
        NextAsync(db, DocumentCounter.PurchaseReturn, ReturnPrefix, ct);

    public static Task<string> NextPaymentNoAsync(AppDbContext db, CancellationToken ct = default) =>
        NextAsync(db, DocumentCounter.SupplierPayment, PaymentPrefix, ct);

    /// <summary>
    /// Zero-padded to six, so sorting the strings sorts the documents for the life of the
    /// deployment. A restaurant writing a thousand bills a year reaches PUR-999999 in a
    /// millennium, and the column has room for twenty characters if it ever needs seven.
    /// </summary>
    private static async Task<string> NextAsync(
        AppDbContext db, string key, string prefix, CancellationToken ct)
    {
        // Self-healing: the migration and the seeder both create these rows, but a counter that
        // has gone missing should not be the reason the Owner cannot record a delivery.
        // ON CONFLICT DO NOTHING makes this a no-op in the normal case.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO document_counter (key, next_number)
            VALUES ({key}, 1)
            ON CONFLICT (key) DO NOTHING
            """, ct);

        var rows = await db.Database
            .SqlQuery<int>($"""
                UPDATE document_counter
                SET next_number = next_number + 1,
                    updated_at_utc = now()
                WHERE key = {key}
                RETURNING next_number - 1 AS "Value"
                """)
            .ToListAsync(ct);

        return $"{prefix}-{rows[0]:000000}";
    }
}
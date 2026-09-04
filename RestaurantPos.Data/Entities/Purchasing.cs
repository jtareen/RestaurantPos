using RestaurantPos.Data.Enums;

namespace RestaurantPos.Data.Entities;

/// <summary>
/// Someone the restaurant buys stock from.
///
/// Carries no balance column. The balance is a SUM over SupplierLedgerEntry and nothing else —
/// a cached balance is a number that can silently disagree with its own ledger, and at a few
/// dozen suppliers there is no reason to carry that risk. The opening balance is a ledger row
/// for the same reason.
/// </summary>
public class Supplier
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public string? ContactPerson { get; set; }

    public string? Phone { get; set; }

    public string? Address { get; set; }

    /// <summary>Default due-date offset on a new purchase. Null means cash terms.</summary>
    public int? CreditDays { get; set; }

    public string? Notes { get; set; }

    /// <summary>
    /// Soft delete. Hard-deletable only while the supplier has no ledger entries at all,
    /// i.e. created by mistake and never used.
    /// </summary>
    public bool IsActive { get; set; } = true;

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }

    public ICollection<Purchase> Purchases { get; set; } = new List<Purchase>();
    public ICollection<SupplierPayment> Payments { get; set; } = new List<SupplierPayment>();
    public ICollection<SupplierLedgerEntry> LedgerEntries { get; set; } = new List<SupplierLedgerEntry>();
}

/// <summary>
/// A goods-received bill. Created posted — there is no draft state. Lines are assembled in
/// memory in the UI, exactly as Cart assembles an order, and the whole document is written in
/// one transaction.
///
/// Frozen on save apart from Notes, SupplierInvoiceNo and DueDate. A wrong bill is voided and
/// re-entered; one whose stock has already been used is corrected with a purchase return.
/// </summary>
public class Purchase
{
    public int Id { get; set; }

    /// <summary>PUR-000123. From DocumentCounter, inside this document's transaction.</summary>
    public string PurchaseNo { get; set; } = "";

    public int SupplierId { get; set; }

    /// <summary>
    /// When the goods were bought. Backdatable — this is the supplier's invoice date, and every
    /// accrual report groups by it. The stock itself arrived when the document was entered.
    /// </summary>
    public DateOnly PurchaseDate { get; set; }

    /// <summary>Defaults to PurchaseDate + Supplier.CreditDays. Drives the overdue list.</summary>
    public DateOnly? DueDate { get; set; }

    /// <summary>The supplier's own bill number. Free text — there is no format to enforce.</summary>
    public string? SupplierInvoiceNo { get; set; }

    /// <summary>
    /// Where the goods landed. One delivery arrives at one door; if half of it belongs in the
    /// cold room, receive it and transfer. Putting this on the line would double the entry work
    /// on every purchase to serve the rare case.
    /// </summary>
    public int StorageLocationId { get; set; }

    // --- Money. All integer paisa, computed by the shared purchase-total helper. ---

    /// <summary>Sum of line totals.</summary>
    public int SubtotalPaisa { get; set; }

    /// <summary>Bill-level discount.</summary>
    public int DiscountPaisa { get; set; }

    // --- Tax. Off by default; the client does not track it. ---

    /// <summary>
    /// None unless the restaurant has turned purchase tax on in settings. Percent is the normal
    /// case; Amount exists for a supplier who prints a flat figure.
    /// </summary>
    public ChargeType TaxType { get; set; } = ChargeType.None;

    /// <summary>Set only when TaxType is Percent.</summary>
    public decimal? TaxRate { get; set; }

    /// <summary>
    /// Null when TaxType is None, so there is exactly one representation of "no tax".
    ///
    /// Exclusive: the tax is added on top and the bill grows by it.
    /// Inclusive: the line totals already contain it, the bill does not grow, and this figure is
    /// worked backwards out of the taxable amount for reporting.
    /// </summary>
    public TaxMode? TaxMode { get; set; }

    /// <summary>Always stored, always 0 when TaxType is None. Never recomputed at read time.</summary>
    public int TaxPaisa { get; set; }

    /// <summary>
    /// Freight, labour, loading. Owed to the supplier and reported as a purchase cost, but
    /// deliberately does not move AvgCostPerBasePaisa: distributing it across lines needs an
    /// allocation rule and a rounding remainder to place, for a number that is small and irregular.
    /// </summary>
    public int OtherChargesPaisa { get; set; }

    /// <summary>What the supplier is owed. Exclusive tax is inside it; inclusive tax already was.</summary>
    public int TotalPaisa { get; set; }

    public string? Notes { get; set; }

    public string CreatedByUserId { get; set; } = "";

    /// <summary>Audit only. Differs from PurchaseDate on a backdated bill.</summary>
    public DateTime CreatedAtUtc { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    // --- Void: reverses stock and the amount owed. The rows stay. ---

    public bool IsVoided { get; set; }
    public DateTime? VoidedAtUtc { get; set; }
    public string? VoidedByUserId { get; set; }
    public string? VoidReason { get; set; }

    public Supplier Supplier { get; set; } = null!;
    public StorageLocation StorageLocation { get; set; } = null!;
    public ICollection<PurchaseLine> Lines { get; set; } = new List<PurchaseLine>();
    public ICollection<PurchaseReturn> Returns { get; set; } = new List<PurchaseReturn>();
    public ICollection<PaymentAllocation> Allocations { get; set; } = new List<PaymentAllocation>();
}

/// <summary>
/// One item on a bill. The same item may legitimately appear twice — two rates, or two expiry
/// dates — so there is deliberately no unique constraint on (purchase, item).
/// </summary>
public class PurchaseLine
{
    public int Id { get; set; }

    public int PurchaseId { get; set; }

    /// <summary>Entry order, not id order.</summary>
    public int LineNo { get; set; }

    /// <summary>Reporting spine. Restrict, and items only ever soft-delete.</summary>
    public int InventoryItemId { get; set; }

    /// <summary>So an old bill reads as it was written.</summary>
    public string ItemNameSnapshot { get; set; } = "";

    public decimal QuantityBase { get; set; }

    /// <summary>What the user actually typed, e.g. 2 (bori).</summary>
    public decimal? QuantityEntered { get; set; }

    public string? EnteredUnitSnapshot { get; set; }

    public decimal? UnitsPerPurchaseSnapshot { get; set; }

    /// <summary>
    /// The money, and authoritative. The user types a rate or a total and the form fills the
    /// other; what is stored is the total, because a rate times a decimal quantity does not
    /// reliably land on a whole paisa.
    /// </summary>
    public int LineTotalPaisa { get; set; }

    /// <summary>LineTotalPaisa / QuantityBase. Costing only — never multiply it back out.</summary>
    public decimal UnitCostPerBasePaisa { get; set; }

    /// <summary>Required when the item tracks expiry. Creates a StockBatch.</summary>
    public DateOnly? ExpiryDate { get; set; }

    public string? BatchCode { get; set; }

    public string? Notes { get; set; }

    public Purchase Purchase { get; set; } = null!;
    public InventoryItem InventoryItem { get; set; } = null!;
    public ICollection<PurchaseReturnLine> ReturnLines { get; set; } = new List<PurchaseReturnLine>();
}

/// <summary>
/// Goods going back to the supplier. Always against a specific purchase, so "you cannot return
/// more than you bought" is a countable rule rather than a judgement call.
///
/// Stock comes out of the purchase's receiving location, never a chosen one — otherwise a
/// return could take a store room negative through the back door.
/// </summary>
public class PurchaseReturn
{
    public int Id { get; set; }

    /// <summary>PRT-000045.</summary>
    public string ReturnNo { get; set; } = "";

    public int PurchaseId { get; set; }

    public DateOnly ReturnDate { get; set; }

    /// <summary>Sum of line totals, valued at the original purchase rates.</summary>
    public int TotalPaisa { get; set; }

    /// <summary>Chip plus free text, same pattern as an order cancellation.</summary>
    public string? Reason { get; set; }

    public string? Notes { get; set; }

    public string CreatedByUserId { get; set; } = "";

    public DateTime CreatedAtUtc { get; set; }

    public bool IsVoided { get; set; }
    public DateTime? VoidedAtUtc { get; set; }
    public string? VoidedByUserId { get; set; }
    public string? VoidReason { get; set; }

    public Purchase Purchase { get; set; } = null!;
    public ICollection<PurchaseReturnLine> Lines { get; set; } = new List<PurchaseReturnLine>();
}

/// <summary>
/// One item going back. The rate is never re-entered: a return is valued at the rate on the
/// original line, because that is what the supplier will credit. Item name, unit and rate are
/// all reachable through the immutable PurchaseLine, so nothing is snapshotted twice.
/// </summary>
public class PurchaseReturnLine
{
    public int Id { get; set; }

    public int PurchaseReturnId { get; set; }

    public int PurchaseLineId { get; set; }

    public decimal QuantityBase { get; set; }

    /// <summary>QuantityBase * the original line's unit cost, rounded half-up.</summary>
    public int LineTotalPaisa { get; set; }

    public PurchaseReturn PurchaseReturn { get; set; } = null!;
    public PurchaseLine PurchaseLine { get; set; } = null!;
}

/// <summary>
/// Money moving between the restaurant and a supplier, in either direction.
/// Frozen on save apart from Notes and Reference. A wrong payment is voided and re-entered.
/// </summary>
public class SupplierPayment
{
    public int Id { get; set; }

    /// <summary>PAY-000210.</summary>
    public string PaymentNo { get; set; } = "";

    public int SupplierId { get; set; }

    public DateOnly PaymentDate { get; set; }

    /// <summary>Paid = we paid them. Received = a refund came back, usually after a return.</summary>
    public PaymentDirection Direction { get; set; } = PaymentDirection.Paid;

    /// <summary>Always positive. Direction carries the sign.</summary>
    public int AmountPaisa { get; set; }

    public PaymentMethod Method { get; set; } = PaymentMethod.Cash;

    /// <summary>Cheque number, transaction id.</summary>
    public string? Reference { get; set; }

    public string? Notes { get; set; }

    public string CreatedByUserId { get; set; } = "";

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? UpdatedAtUtc { get; set; }

    public bool IsVoided { get; set; }
    public DateTime? VoidedAtUtc { get; set; }
    public string? VoidedByUserId { get; set; }
    public string? VoidReason { get; set; }

    public Supplier Supplier { get; set; } = null!;
    public ICollection<PaymentAllocation> Allocations { get; set; } = new List<PaymentAllocation>();
}

/// <summary>
/// Which bills a payment settled. Written automatically oldest-bill-first, and editable by the
/// Owner before saving; anything left over is on account.
///
/// Allocations are linkage, not money. The money is the payment document and its ledger entry.
/// That is why voiding a payment deletes these rows outright while the ledger keeps both the
/// original entry and its reversal: every per-bill figure recomputes correctly with no filter,
/// and there is no third state to reason about.
/// </summary>
public class PaymentAllocation
{
    public int Id { get; set; }

    public int SupplierPaymentId { get; set; }

    public int PurchaseId { get; set; }

    public int AmountPaisa { get; set; }

    public SupplierPayment SupplierPayment { get; set; } = null!;
    public Purchase Purchase { get; set; } = null!;
}

/// <summary>
/// The money ledger. Append-only: no updates, no deletes, ever.
///
/// The supplier balance is a plain SUM over this table with no exclusions — never a filter on
/// is_voided, because voiding a document writes a reversal row here rather than hiding one.
/// A query that has to remember a filter is a query that will one day forget it.
///
/// Deliberately carries no running balance column, unlike StockMovement. Documents are
/// backdatable, so a stored running balance would be right in posting order and wrong in date
/// order — and the Owner reads a statement in date order. The current balance is a SUM, which
/// is order-independent and cannot drift; the statement's running balance is computed in the
/// query, ordered by (entry_date, id).
/// </summary>
public class SupplierLedgerEntry
{
    public int Id { get; set; }

    public int SupplierId { get; set; }

    /// <summary>The document's own date, so statements read chronologically.</summary>
    public DateOnly EntryDate { get; set; }

    public SupplierLedgerEntryType EntryType { get; set; }

    /// <summary>
    /// Signed, never zero. Positive means the restaurant owes the supplier more.
    /// A purchase is positive; a payment we made is negative; a return is negative; a refund we
    /// received is positive. A supplier balance below zero means we are in advance with them.
    /// </summary>
    public int AmountPaisa { get; set; }

    public int? PurchaseId { get; set; }

    public int? PurchaseReturnId { get; set; }

    public int? SupplierPaymentId { get; set; }

    /// <summary>Set on reversal rows only. One reversal per entry, enforced by a unique index.</summary>
    public int? ReversesEntryId { get; set; }

    /// <summary>Opening and adjustment reasons live here.</summary>
    public string? Notes { get; set; }

    public string CreatedByUserId { get; set; } = "";

    public DateTime CreatedAtUtc { get; set; }

    public Supplier Supplier { get; set; } = null!;
    public Purchase? Purchase { get; set; }
    public PurchaseReturn? PurchaseReturn { get; set; }
    public SupplierPayment? SupplierPayment { get; set; }
    public SupplierLedgerEntry? ReversesEntry { get; set; }
}

/// <summary>
/// Human-readable document numbers.
///
/// Incremented with UPDATE ... RETURNING inside the document's own transaction, taking a row
/// lock — the same idiom as BusinessDay.NextOrderNum, and never MAX(...) + 1. Because the
/// increment is inside the transaction, a rollback un-numbers the document and the sequence has
/// no gaps, which matters when the Owner is looking for bill number 47 and there isn't one.
/// </summary>
public class DocumentCounter
{
    public const string Purchase = "purchase";
    public const string PurchaseReturn = "purchase_return";
    public const string SupplierPayment = "supplier_payment";

    public static readonly string[] All = [Purchase, PurchaseReturn, SupplierPayment];

    public string Key { get; set; } = "";

    public int NextNumber { get; set; } = 1;

    public DateTime? UpdatedAtUtc { get; set; }
}
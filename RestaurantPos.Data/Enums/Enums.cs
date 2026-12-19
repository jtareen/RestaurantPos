namespace RestaurantPos.Data.Enums;

// All enums are persisted as varchar using snake_case names via SnakeCaseEnumConverter.
// Every enum column also carries an IN-list check constraint generated from the same
// converter, so the database and the CLR type can never drift apart.

/// <summary>open | closed</summary>
public enum BusinessDayStatus
{
    Open,
    Closed
}

/// <summary>dine_in | take_away</summary>
public enum OrderType
{
    DineIn,
    TakeAway
}

/// <summary>
/// pending | in_progress | completed | cancelled
///
/// Only the four states that carry an invariant the database enforces. Pending means no KOT and
/// no stock deducted; completed means paid and frozen; cancelled means dead and the table freed.
/// ux_open_order_per_table and ix_order_status both name these in raw SQL, which is exactly why
/// they cannot be configurable.
///
/// Everything between confirming and paying — Preparing, Ready, Served, or whatever a particular
/// restaurant calls its steps — is an OrderStage row rather than a member here. An order in any
/// of them is in_progress, and which one it sits in is a foreign key.
/// </summary>
public enum OrderStatus
{
    Pending,
    InProgress,
    Completed,
    Cancelled
}

/// <summary>none | percent | amount</summary>
public enum ChargeType
{
    None,
    Percent,
    Amount
}

/// <summary>
/// exclusive | inclusive
///
/// Whether a tax figure sits on top of the amounts it is calculated from, or is already
/// inside them. Only ever meaningful next to a <see cref="ChargeType"/> that is not None.
///
/// Exclusive: line totals are net, tax is added, the bill grows by the tax.
/// Inclusive: line totals already contain the tax, the bill does not grow, and the tax
/// figure is worked backwards out of the amounts for reporting.
/// </summary>
public enum TaxMode
{
    Exclusive,
    Inclusive
}

/// <summary>item | deal_header | deal_component</summary>
public enum LineType
{
    Item,
    DealHeader,
    DealComponent
}

/// <summary>
/// english | urdu
///
/// Which name the order screens show on a menu tile. One name per tile, not both — a tile is
/// scanned at arm's length while a table waits, and a second line halves how many fit on screen.
/// An item with no Urdu name falls back to English whatever this says, so a half-translated menu
/// still works.
///
/// Separate from the printing language: what a cook reads off a ticket and what a waiter taps on
/// a screen are different decisions, and a restaurant may well want them set differently.
/// </summary>
public enum DisplayLanguage
{
    English,
    Urdu
}

/// <summary>paid | unpaid</summary>
public enum ExpensePaymentStatus
{
    Paid,
    Unpaid
}

/// <summary>
/// kg_g | litre_ml | dozen_pcs | pack_pcs | box_pcs | carton_bottles | kg_only | litre_only
/// | pcs_only | custom
///
/// How an ingredient is bought against how it is used, and the only thing that decides what
/// the UI locks on the item form. The three "only" presets mean there is no smaller unit at
/// all — bought and used the same way, factor 1.
///
/// Stored so the form can re-highlight the button the Owner originally pressed. Everything
/// functional lives in the three columns it fills in — purchase_unit, base_unit and
/// units_per_purchase — so a preset is a shortcut, never a constraint on what can be entered.
/// </summary>
public enum UnitPreset
{
    KgG,
    LitreMl,
    DozenPcs,
    PackPcs,
    BoxPcs,
    CartonBottles,
    KgOnly,
    LitreOnly,
    PcsOnly,
    Custom
}

/// <summary>
/// opening | purchase | purchase_return | transfer_in | transfer_out | sale | wastage | adjustment
///
/// <c>opening</c> is stock that was already in the building on installation day. It carries a cost
/// and sets the weighted average, but it is not a purchase and never appears in a purchase report.
///
/// <c>wastage</c> is separated from <c>adjustment</c> because "how much did we throw away, and what
/// was it worth" is a question a free-text note cannot answer. <c>adjustment</c> is now strictly a
/// count correction.
/// </summary>
public enum MovementType
{
    Opening,
    Purchase,
    PurchaseReturn,
    TransferIn,
    TransferOut,
    Sale,
    Wastage,
    Adjustment
}

/// <summary>
/// count_correction | expired | spoiled | damaged | spillage | staff_meal | other
///
/// Required on a wastage movement, optional on an adjustment. This is the column the wastage
/// report groups by.
/// </summary>
public enum StockReason
{
    CountCorrection,
    Expired,
    Spoiled,
    Damaged,
    Spillage,
    StaffMeal,
    Other
}

/// <summary>
/// paid | received
///
/// Which way the money went. The amount is always positive; direction carries the sign.
/// <c>received</c> is a refund coming back from a supplier, usually after a return.
/// </summary>
public enum PaymentDirection
{
    Paid,
    Received
}

/// <summary>cash | bank_transfer | cheque | card | other</summary>
public enum PaymentMethod
{
    Cash,
    BankTransfer,
    Cheque,
    Card,
    Other
}

/// <summary>
/// opening | purchase | purchase_return | payment | adjustment
///
/// The five shapes a supplier ledger row can take. <c>adjustment</c> exists for the case every
/// khata has: the supplier's book and yours differ and nobody can find why.
/// </summary>
public enum SupplierLedgerEntryType
{
    Opening,
    Purchase,
    PurchaseReturn,
    Payment,
    Adjustment
}

/// <summary>
/// always | ask | never
///
/// Whether taking payment prints the final receipt. Always is first so the CLR default is the
/// behaviour every restaurant had before this setting existed. Ask puts a "Print receipt" box,
/// ticked, on the payment dialog; the service still decides, so Always and Never hold whatever
/// the page sends.
/// </summary>
public enum ReceiptPrintMode
{
    Always,
    Ask,
    Never
}

/// <summary>
/// tables | counter
///
/// How the till takes orders. Tables is first so the CLR default is the behaviour every
/// restaurant had before this setting existed: pick a table, an area or take-away first. Counter
/// skips that step — orders carry no table or area, only dine-in or take-away — and the till goes
/// back to an empty menu after each KOT. Areas and tables are kept, just unused.
/// </summary>
public enum ServiceMode
{
    Tables,
    Counter
}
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

/// <summary>pending | preparing | ready | served | completed | cancelled</summary>
public enum OrderStatus
{
    Pending,
    Preparing,
    Ready,
    Served,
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

/// <summary>kg_g | litre_ml | dozen_pcs | kg_only | litre_only | pcs_only | pack_pcs | custom</summary>
public enum UnitPreset
{
    KgG,
    LitreMl,
    DozenPcs,
    KgOnly,
    LitreOnly,
    PcsOnly,
    PackPcs,
    Custom
}

/// <summary>store | kitchen</summary>
public enum StockLocation
{
    Store,
    Kitchen
}

/// <summary>purchase | transfer_in | transfer_out | sale | adjustment</summary>
public enum MovementType
{
    Purchase,
    TransferIn,
    TransferOut,
    Sale,
    Adjustment
}
namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// Labels in both languages. Not a resource file, because this is a fixed set of about twenty
/// strings on two ticket layouts and there is no third language coming — a .resx here would be
/// ceremony without benefit.
///
/// The Urdu wording is a starting point and worth a read-through by someone who will be handed
/// these bills. Changing a string here changes it everywhere it prints.
/// </summary>
public sealed record ReceiptStrings
{
    public required bool IsUrdu { get; init; }

    public required string Order { get; init; }
    public required string Batch { get; init; }
    public required string DineIn { get; init; }
    public required string TakeAway { get; init; }
    public required string Table { get; init; }
    public required string Note { get; init; }
    public required string OrderNote { get; init; }
    public required string Cancelled { get; init; }
    public required string Reprint { get; init; }
    public required string Voided { get; init; }

    public required string Bill { get; init; }
    public required string Item { get; init; }
    public required string Amount { get; init; }
    public required string Subtotal { get; init; }
    public required string Discount { get; init; }
    public required string ServiceCharge { get; init; }
    public required string Tax { get; init; }
    public required string Rounding { get; init; }
    public required string Total { get; init; }
    public required string ServedBy { get; init; }
    public required string NotAReceipt { get; init; }
    public required string ThankYou { get; init; }

    public static ReceiptStrings For(PrintLanguage language) =>
        language == PrintLanguage.Urdu ? Urdu : English;

    public static readonly ReceiptStrings English = new()
    {
        IsUrdu = false,
        Order = "Order",
        Batch = "Batch",
        DineIn = "Dine-in",
        TakeAway = "Take-away",
        Table = "Table",
        Note = "Note",
        OrderNote = "Order note",
        Cancelled = "*** CANCELLED ***",
        Reprint = "-- REPRINT --",
        Voided = "*** VOIDED ***",
        Bill = "Bill",
        Item = "Item",
        Amount = "Amount",
        Subtotal = "Subtotal",
        Discount = "Discount",
        ServiceCharge = "Service charge",
        Tax = "Tax",
        Rounding = "Rounding",
        Total = "TOTAL",
        ServedBy = "Served by",
        NotAReceipt = "NOT A RECEIPT - BILL ONLY",
        ThankYou = "Thank you"
    };

    public static readonly ReceiptStrings Urdu = new()
    {
        IsUrdu = true,
        Order = "آرڈر",
        Batch = "بیچ",
        DineIn = "ڈائن اِن",
        TakeAway = "پارسل",
        Table = "میز",
        Note = "نوٹ",
        OrderNote = "آرڈر نوٹ",
        Cancelled = "منسوخ",
        Reprint = "دوبارہ پرنٹ",
        Voided = "منسوخ شدہ",
        Bill = "بل",
        Item = "آئٹم",
        Amount = "رقم",
        Subtotal = "مجموعہ",
        Discount = "رعایت",
        ServiceCharge = "سروس چارج",
        Tax = "ٹیکس",
        Rounding = "راؤنڈنگ",
        Total = "کل رقم",
        ServedBy = "خدمت",
        NotAReceipt = "یہ رسید نہیں - صرف بل",
        ThankYou = "شکریہ"
    };
}
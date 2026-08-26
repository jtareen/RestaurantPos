namespace RestaurantPos.Web.Services.Printing;

/// <summary>
/// What a kitchen ticket needs. Deliberately its own shape rather than an entity: the KOT is
/// built from snapshots and printed once, and coupling it to <c>order_item</c> would drag EF
/// tracking and lazy loading into a code path that runs while a cook is waiting.
/// </summary>
public sealed record KotPrintModel
{
    public required int OrderNum { get; init; }
    public required int BatchNo { get; init; }

    /// <summary>"Dine-in" or "Take-away".</summary>
    public required string OrderTypeLabel { get; init; }

    /// <summary>Composed code such as "G1". Null for area-level and take-away orders.</summary>
    public string? TableLabel { get; init; }

    public string? AreaName { get; init; }
    public required string TakenBy { get; init; }
    public required DateTime PrintedAtLocal { get; init; }
    public string? OrderNotes { get; init; }

    /// <summary>
    /// True for the slip that prints when a printed line is voided. Same layout, inverted
    /// meaning, and the banner is what stops a cook reading it as a new order.
    /// </summary>
    public bool IsCancellation { get; init; }

    /// <summary>Set on a reprint of an earlier batch, so nobody cooks it twice.</summary>
    public bool IsReprint { get; init; }

    public required IReadOnlyList<KotPrintLine> Lines { get; init; }
}

public sealed record KotPrintLine
{
    public required int Quantity { get; init; }
    public required string Name { get; init; }
    public string? NameUr { get; init; }
    public string? VariantName { get; init; }
    public string? Notes { get; init; }

    /// <summary>Components print indented under their deal so the cook sees the grouping.</summary>
    public string? DealName { get; init; }
}

/// <summary>
/// What a bill needs. Every money figure arrives already computed by the shared totals helper —
/// nothing here adds anything up, because a printed total that disagrees with the screen is the
/// exact failure the single-helper rule exists to prevent.
/// </summary>
public sealed record BillPrintModel
{
    public required string RestaurantName { get; init; }
    public string? Address { get; init; }
    public string? Phone { get; init; }

    /// <summary>Raw bytes of the configured logo, already read from disk. Null when unset.</summary>
    public byte[]? Logo { get; init; }

    public required int OrderNum { get; init; }
    public required string BusinessDateLabel { get; init; }
    public required string OrderTypeLabel { get; init; }
    public string? TableLabel { get; init; }
    public string? AreaName { get; init; }
    public required string TakenBy { get; init; }
    public required DateTime PrintedAtLocal { get; init; }

    public required IReadOnlyList<BillPrintLine> Lines { get; init; }

    public required int SubtotalPaisa { get; init; }
    public int DiscountPaisa { get; init; }

    /// <summary>"Discount (10%)" or just "Discount". Built from the snapshotted rate.</summary>
    public string? DiscountLabel { get; init; }

    public int ServiceChargePaisa { get; init; }
    public string? ServiceChargeLabel { get; init; }

    public int TaxPaisa { get; init; }
    public string? TaxLabel { get; init; }

    /// <summary>Always 0–99. Printed as its own line so the total visibly reconciles.</summary>
    public int RoundingPaisa { get; init; }

    public required int TotalPaisa { get; init; }

    /// <summary>
    /// A bill printed before payment — the "print bill" button available at every live status.
    /// Marked on the paper so a proforma is never mistaken for a settled receipt.
    /// </summary>
    public bool IsProforma { get; init; }

    public bool IsReprint { get; init; }
    public bool IsVoided { get; init; }
}

public sealed record BillPrintLine
{
    public required int Quantity { get; init; }
    public required string Name { get; init; }
    public string? NameUr { get; init; }
    public string? VariantName { get; init; }
    public required int UnitPricePaisa { get; init; }
    public required int LineTotalPaisa { get; init; }

    /// <summary>Carries the bundle price; its components print under it unpriced.</summary>
    public bool IsDealHeader { get; init; }

    public bool IsDealComponent { get; init; }

    /// <summary>Struck lines still appear on the bill, excluded from the subtotal.</summary>
    public bool IsVoided { get; init; }

    /// <summary>
    /// Units cancelled off a line that otherwise stands. Printed as a note under it, because a
    /// customer who cancelled one of five rotis should be able to see that on the paper rather
    /// than having to trust the arithmetic.
    /// </summary>
    public int VoidedQuantity { get; init; }
}
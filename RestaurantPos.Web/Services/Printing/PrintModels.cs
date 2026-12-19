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
    /// The named kitchen this ticket is for. Null on the default kitchen's ticket, which keeps
    /// the layout identical to a restaurant that has no kitchens at all.
    /// </summary>
    public string? KitchenName { get; init; }

    /// <summary>Part of the file name, so two kitchens' tickets from one batch don't collide.</summary>
    public int? KitchenStationId { get; init; }

    /// <summary>
    /// True for the slip that prints when a printed line is voided. Same layout, inverted
    /// meaning, and the banner is what stops a cook reading it as a new order.
    /// </summary>
    public bool IsCancellation { get; init; }

    /// <summary>Set on a reprint of an earlier batch, so nobody cooks it twice.</summary>
    public bool IsReprint { get; init; }

    /// <summary>
    /// Set on the ticket printed when a cancelled order is restored from the recycle bin. The
    /// kitchen was told to stop with a CANCELLED slip, so this one has to tell them to start
    /// again — a plain ticket could be mistaken for a duplicate, a DUPLICATE banner for one to bin.
    /// </summary>
    public bool IsRestored { get; init; }

    /// <summary>
    /// Plain items and deals together, in the waiter's entry order. A deal is one entry carrying
    /// its components, not a component list each repeating the deal's name — which is what the
    /// flat shape here used to force, and why the deal name printed once per component.
    /// </summary>
    public required IReadOnlyList<KotPrintEntry> Entries { get; init; }
}

/// <summary>
/// One line on a kitchen ticket. A deal is the same record with <see cref="Components"/> filled
/// in, because everything a deal needs — a name in two languages, a quantity, a place in the
/// order — is what a plain item needs too.
/// </summary>
public sealed record KotPrintEntry
{
    public required int Quantity { get; init; }
    public required string Name { get; init; }
    public string? NameUr { get; init; }
    public string? VariantName { get; init; }
    public string? VariantNameUr { get; init; }
    public string? Notes { get; init; }

    /// <summary>Empty on a plain item.</summary>
    public IReadOnlyList<KotPrintEntry> Components { get; init; } = [];

    public bool IsDeal => Components.Count > 0;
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

    public required IReadOnlyList<BillPrintEntry> Entries { get; init; }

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

/// <summary>
/// One charged line. A deal carries its components here rather than as sibling rows, so the
/// builder can put the bundle's price underneath the things it bought — which is the order a
/// customer reads it in.
/// </summary>
public sealed record BillPrintEntry
{
    public required int Quantity { get; init; }
    public required string Name { get; init; }
    public string? NameUr { get; init; }
    public string? VariantName { get; init; }
    public string? VariantNameUr { get; init; }
    public required int UnitPricePaisa { get; init; }
    public required int LineTotalPaisa { get; init; }

    /// <summary>Empty on a plain item. Components are listed unpriced, under the name.</summary>
    public IReadOnlyList<BillPrintComponent> Components { get; init; } = [];

    /// <summary>Struck lines still appear on the bill, excluded from the subtotal.</summary>
    public bool IsVoided { get; init; }

    /// <summary>
    /// Units cancelled off a line that otherwise stands. Printed as a note under it, because a
    /// customer who cancelled one of five rotis should be able to see that on the paper rather
    /// than having to trust the arithmetic.
    /// </summary>
    public int VoidedQuantity { get; init; }

    public bool IsDeal => Components.Count > 0;
}

/// <summary>What came inside a deal. Never priced — the bundle price sits on the entry.</summary>
public sealed record BillPrintComponent
{
    public required int Quantity { get; init; }
    public required string Name { get; init; }
    public string? NameUr { get; init; }
    public string? VariantName { get; init; }
    public string? VariantNameUr { get; init; }
}
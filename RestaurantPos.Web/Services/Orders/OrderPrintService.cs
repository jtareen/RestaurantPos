using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using Microsoft.Extensions.Options;
using RestaurantPos.Web.Services.Inventory;
using RestaurantPos.Web.Services.Media;
using RestaurantPos.Web.Services.Printing;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>Result of a KOT batch: what was stamped, and whether it reached the printer.</summary>
/// <summary>
/// What a dispatch did. <paramref name="LineCount"/> is everything stamped;
/// <paramref name="KitchenLineCount"/> is the subset that reached paper.
/// </summary>
public sealed record KotOutcome(
    bool Stamped, int BatchNo, int LineCount, int KitchenLineCount, PrintResult Print,
    IReadOnlyList<KotKitchenFailure>? Failed = null)
{
    /// <summary>The kitchens whose ticket did not print, for the retry. Empty when all did.</summary>
    public IReadOnlyList<KotKitchenFailure> Failures => Failed ?? [];

    /// <summary>Nothing new at all. Not a failure — everything is already dispatched.</summary>
    public bool NothingToPrint => Stamped && LineCount == 0;

    /// <summary>
    /// Lines were dispatched but none of them was the kitchen's — an order of bottled drinks.
    /// Distinct from NothingToPrint, because something did happen and the caller should say so
    /// rather than reporting a silent printer.
    /// </summary>
    public bool CounterOnly => Stamped && LineCount > 0 && KitchenLineCount == 0;
}

/// <summary>
/// One kitchen's ticket that did not print. A null id is the default kitchen, which has no name.
/// </summary>
public sealed record KotKitchenFailure(int? KitchenStationId, string? KitchenName, string Error)
{
    public string Label => KitchenName ?? "Kitchen";
}

/// <summary>One batch the kitchen has had, with the kitchens it went to. What the reprint picker offers.</summary>
public sealed record KotBatchOption(
    int BatchNo, DateTime PrintedAtUtc, IReadOnlyList<KotKitchenOption> Kitchens);

/// <summary>A kitchen a batch went to. A null id is the default kitchen, which has no name.</summary>
public sealed record KotKitchenOption(int? KitchenStationId, string? KitchenName)
{
    public string Label => KitchenName ?? "Kitchen";
}

/// <summary>
/// Turns orders into tickets.
///
/// The sequencing rule that governs everything here: **the database transaction commits first,
/// then the printer is spoken to.** A kitchen printer switched off at the wall must not roll
/// back a status transition, and a receipt printer out of paper must not roll back a payment
/// already taken. When a print fails the data is already correct and the reprint button works,
/// because <c>kot_batch_no</c> makes replaying a batch a query rather than a state change.
/// </summary>
public sealed class OrderPrintService(
    IDbContextFactory<AppDbContext> factory,
    IReceiptPrinter printer,
    IPrinterConfigProvider printerConfig,
    SaleDeductionService deductions,
    IOptions<ImageOptions> images,
    ILogger<OrderPrintService> logger)
{
    /// <summary>
    /// Stamps every unprinted, unvoided line with the next batch number and sends that batch to
    /// the kitchen.
    ///
    /// Batch 1 usually fires on the pending -> preparing transition. Batches 2, 3... fire
    /// whenever someone presses "print new items" after a table adds more, which is exactly why
    /// KOT printing is line-level rather than order-level: a table that orders karahi and then
    /// adds cold drinks must not have the karahi printed twice.
    /// </summary>
    public async Task<KotOutcome> PrintKotAsync(int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var order = await db.Set<CustomerOrder>()
            .Include(o => o.Items)
            .Include(o => o.Area)
            .Include(o => o.DiningTable).ThenInclude(t => t!.Area)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

        if (order is null)
        {
            return new KotOutcome(false, 0, 0, 0, PrintResult.Fail("That order no longer exists."));
        }

        // Every undispatched line, kitchen or not. The stamp means "dispatched to wherever this
        // goes", not "ink hit paper" — a bottled drink is dispatched to the person already
        // looking at the order. Stock deduction, the new-items badge and the void-versus-delete
        // rule all read this column, and all three would break silently on a line that never
        // got stamped.
        var pending = order.Items
            .Where(l => l.KotPrintedAtUtc is null && !l.IsVoided)
            .OrderBy(l => l.LineNo)
            .ToList();

        if (pending.Count == 0)
        {
            return new KotOutcome(true, 0, 0, 0, PrintResult.Ok());
        }

        var batchNo = (order.Items.Max(l => l.KotBatchNo) ?? 0) + 1;
        var now = DateTime.UtcNow;

        foreach (var line in pending)
        {
            line.KotPrintedAtUtc = now;
            line.KotBatchNo = batchNo;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        // Stock comes off here: after the stamping has committed, before the printer is spoken
        // to. Before, because printing opens a socket and a printer that has been switched off
        // holds this for seconds — the kitchen's stock should already be right by then.
        //
        // Never awaited for its result beyond logging. A missing stock row or an unconfigured
        // sales point must not stop food being cooked, and the service's own guard column means
        // anything it could not do stays pending for the next pass rather than being lost.
        var deduction = await deductions.DeductPendingAsync(order.Id, ct);

        if (!deduction.Succeeded)
        {
            logger.LogError(
                "Order {OrderNum}: KOT printed but stock was not deducted — {Error}",
                order.OrderNum, deduction.Error);
        }

        // Only the kitchen's share reaches paper. A drinks-only order stamps its lines, deducts
        // its stock, and prints nothing at all — which is correct, and is why this returns
        // CounterOnly rather than a failed print.
        var forKitchen = pending.Where(l => l.SendsToKitchen).ToList();

        if (forKitchen.Count == 0)
        {
            return new KotOutcome(true, batchNo, pending.Count, 0, PrintResult.Ok());
        }

        // One ticket per kitchen. Stamping and stock above happened once for the whole send, so a
        // kitchen whose printer fails is retried on its own and nothing is stamped or deducted twice.
        var (print, failed) = await PrintByKitchenAsync(
            db, order, forKitchen, batchNo, isCancellation: false, isReprint: false, only: null, ct);

        return new KotOutcome(true, batchNo, pending.Count, forKitchen.Count, print, failed);
    }

    /// <summary>
    /// Prints a batch again for the kitchens whose ticket failed the first time. Printed as a
    /// normal ticket, not a reprint: those kitchens never received it, and a REPRINT banner would
    /// tell their cook it is already being made. Pure read — no stamping, no state change.
    /// </summary>
    public async Task<KotOutcome> RetryKotAsync(
        int orderId, int batchNo, IReadOnlyCollection<int?> kitchens, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await LoadForPrintAsync(db, orderId, ct);
        if (order is null) return new KotOutcome(false, batchNo, 0, 0, PrintResult.Fail("That order no longer exists."));

        var lines = order.Items
            .Where(l => l.KotBatchNo == batchNo && !l.IsVoided && l.SendsToKitchen)
            .OrderBy(l => l.LineNo)
            .ToList();

        var (print, failed) = await PrintByKitchenAsync(
            db, order, lines, batchNo, isCancellation: false, isReprint: false, only: kitchens, ct);

        return new KotOutcome(true, batchNo, lines.Count, lines.Count, print, failed);
    }

    /// <summary>
    /// Reprints an earlier batch verbatim. Marked as a reprint on the paper so nobody cooks it
    /// twice. Pure read — no stamping, no state change.
    /// </summary>
    public async Task<PrintResult> ReprintKotAsync(
        int orderId, int batchNo, IReadOnlyCollection<int?>? kitchens = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await LoadForPrintAsync(db, orderId, ct);
        if (order is null) return PrintResult.Fail("That order no longer exists.");

        var lines = order.Items
            .Where(l => l.KotBatchNo == batchNo && !l.IsVoided && l.SendsToKitchen)
            .OrderBy(l => l.LineNo)
            .ToList();

        if (lines.Count == 0) return PrintResult.Fail("There's nothing in that batch for the kitchen.");

        var (print, _) = await PrintByKitchenAsync(
            db, order, lines, batchNo, isCancellation: false, isReprint: true, only: kitchens, ct);

        return print;
    }

    /// <summary>
    /// The batches that could be reprinted, oldest first, each with the kitchens that would get a
    /// ticket. Uses the same line filter and kitchen grouping as the reprint itself, so the picker
    /// never offers a kitchen that would print nothing.
    /// </summary>
    public async Task<IReadOnlyList<KotBatchOption>> ListKotBatchesAsync(
        int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await LoadForPrintAsync(db, orderId, ct);
        if (order is null) return [];

        var batches = order.Items
            .Where(l => l.KotBatchNo is not null && !l.IsVoided && l.SendsToKitchen)
            .GroupBy(l => l.KotBatchNo!.Value)
            .OrderBy(g => g.Key);

        var result = new List<KotBatchOption>();

        foreach (var batch in batches)
        {
            var groups = await GroupByKitchenAsync(db, batch.ToList(), ct);

            result.Add(new KotBatchOption(
                batch.Key,
                batch.Min(l => l.KotPrintedAtUtc ?? DateTime.UtcNow),
                groups.Select(g => new KotKitchenOption(g.KitchenStationId, g.KitchenName)).ToList()));
        }

        return result;
    }

    /// <summary>
    /// The cancellation slip. This is the step people forget, and it is the difference between
    /// the software working and the food still arriving at a table that cancelled it.
    /// </summary>
    /// <param name="cancelledNow">
    /// Units taken off a partly voided line by this void, so the slip says this void's units
    /// rather than the line's running total. Null where no single void is being reported.
    /// </param>
    public async Task<PrintResult> PrintCancellationAsync(
        int orderId, IReadOnlyCollection<int> orderItemIds, int? cancelledNow = null,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await LoadForPrintAsync(db, orderId, ct);
        if (order is null) return PrintResult.Fail("That order no longer exists.");

        // Voiding a bottled drink prints nothing: the kitchen was never told about it, so there
        // is nothing to tell them to stop.
        var lines = order.Items
            .Where(l => orderItemIds.Contains(l.Id)
                && l.LineType != LineType.DealHeader
                && l.SendsToKitchen)
            .OrderBy(l => l.LineNo)
            .ToList();

        // A partial cancel leaves IsVoided false, so nothing downstream may filter on it here.
        // The ids the caller passed are the whole instruction.

        // A voided deal header contributes nothing the kitchen can cook, but its components do,
        // so pull those in when only the header was named.
        var headerIds = order.Items
            .Where(l => orderItemIds.Contains(l.Id) && l.LineType == LineType.DealHeader)
            .Select(l => l.Id)
            .ToHashSet();

        if (headerIds.Count > 0)
        {
            lines.AddRange(order.Items
                .Where(l => l.ParentOrderItemId is not null
                    && headerIds.Contains(l.ParentOrderItemId.Value)
                    && l.SendsToKitchen)
                .OrderBy(l => l.LineNo));
        }

        if (lines.Count == 0) return PrintResult.Ok();

        var batchNo = lines.Max(l => l.KotBatchNo) ?? 0;

        // Each kitchen is told about its own items, on its own printer. One slip at the main
        // printer would leave the grill cooking something the table already cancelled.
        var (print, _) = await PrintByKitchenAsync(
            db, order, lines, batchNo, isCancellation: true, isReprint: false, only: null, ct,
            cancelledNow: cancelledNow);

        return print;
    }

    /// <summary>Cancelling a whole order after the kitchen has seen it.</summary>
    public async Task<PrintResult> PrintOrderCancellationAsync(
        int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var printed = await db.Set<OrderItem>().AsNoTracking()
            // A line voided earlier already had its own slip; telling the kitchen twice to stop
            // the same dish reads as a second dish.
            .Where(l => l.OrderId == orderId && l.KotPrintedAtUtc != null && l.SendsToKitchen
                && !l.IsVoided)
            .Select(l => l.Id)
            .ToListAsync(ct);

        return printed.Count == 0
            ? PrintResult.Ok()
            : await PrintCancellationAsync(orderId, printed, ct: ct);
    }

    /// <summary>
    /// The ticket for an order restored from the recycle bin: everything the kitchen had been
    /// sent and is still on the bill, under a RESTORED banner, one ticket per kitchen. Pure read
    /// — no stamping, no stock; the lines keep the batches they were first printed in.
    /// </summary>
    public async Task<PrintResult> PrintRestoredAsync(int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await LoadForPrintAsync(db, orderId, ct);
        if (order is null) return PrintResult.Fail("That order no longer exists.");

        var lines = order.Items
            .Where(l => l.KotPrintedAtUtc != null
                && !l.IsVoided
                && l.SendsToKitchen
                && l.LineType != LineType.DealHeader)
            .OrderBy(l => l.LineNo)
            .ToList();

        if (lines.Count == 0) return PrintResult.Ok();

        var batchNo = lines.Max(l => l.KotBatchNo) ?? 0;

        var (print, _) = await PrintByKitchenAsync(
            db, order, lines, batchNo, isCancellation: false, isReprint: false, only: null, ct,
            isRestored: true);

        return print;
    }

    /// <summary>
    /// The customer bill.
    /// </summary>
    /// <param name="isProforma">
    /// True for the "print bill" button available at any live status — the slip a customer reads
    /// before paying. Marked on the paper so it is never mistaken for a settled receipt.
    /// </param>
    public async Task<PrintResult> PrintBillAsync(
        int orderId, bool isProforma, bool isReprint = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await LoadForPrintAsync(db, orderId, ct);
        if (order is null) return PrintResult.Fail("That order no longer exists.");

        var settings = await db.Set<RestaurantSettings>().AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == 1, ct);

        if (settings is null) return PrintResult.Fail("Restaurant settings are missing.");

        var day = await db.Set<BusinessDay>().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == order.BusinessDayId, ct);

        var takenBy = await WaiterNameAsync(db, order, ct);

        // Components hang off their deal rather than sitting beside it as sibling rows, so the
        // bundle's price can print underneath the things it bought — which is the order a
        // customer reads it in, and the reason the old flat list could not produce it.
        var components = ShowComponents
            ? order.Items
                .Where(l => l.LineType == LineType.DealComponent && l.ParentOrderItemId is not null)
                .OrderBy(l => l.LineNo)
                .GroupBy(l => l.ParentOrderItemId!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlyList<BillPrintComponent>)g
                        .Select(c => new BillPrintComponent
                        {
                            Quantity = c.Quantity,
                            Name = c.ItemNameSnapshot ?? "",
                            NameUr = c.ItemNameUrSnapshot,
                            VariantName = c.VariantNameSnapshot,
                            VariantNameUr = c.VariantNameUrSnapshot
                        })
                        .ToList())
            : [];

        // The same dish sent in two batches is one thing to the customer, so repeats print as one
        // entry. Only what prints changes: every total below comes from the order itself.
        var entries = MergeRepeats(
                order.Items
                    .Where(l => l.LineType != LineType.DealComponent)
                    .OrderBy(l => l.LineNo)
                    .ToList(),
                order.Items)
            .Select(group =>
            {
                var l = group[0];

                return new BillPrintEntry
                {
                    Quantity = group.Sum(g => g.Quantity),

                    // Snapshots, always. A reprint carries the name the bill was printed with, even
                    // after the dish has been renamed or the size deleted.
                    Name = l.LineType == LineType.DealHeader
                        ? l.DealNameSnapshot ?? ""
                        : l.ItemNameSnapshot ?? "",
                    NameUr = l.LineType == LineType.DealHeader
                        ? l.DealNameUrSnapshot
                        : l.ItemNameUrSnapshot,
                    VariantName = l.LineType == LineType.DealHeader ? null : l.VariantNameSnapshot,
                    VariantNameUr = l.LineType == LineType.DealHeader ? null : l.VariantNameUrSnapshot,
                    UnitPricePaisa = l.UnitPricePaisa,

                    // What is still charged for, by the helper the subtotal is summed with, so the
                    // lines on the paper add up to the subtotal under them. TotalPricePaisa keeps
                    // the full ordered amount after a partial cancel.
                    LineTotalPaisa = group.Sum(OrderTotals.Billable),
                    Components = l.LineType == LineType.DealHeader
                        ? MergeComponents(group, components)
                        : [],
                    IsVoided = l.IsVoided,
                    VoidedQuantity = l.VoidedQuantity
                };
            })
            .ToList();

        var model = new BillPrintModel
        {
            RestaurantName = settings.RestaurantName,
            Address = settings.Address,
            Phone = settings.Phone,
            Logo = await ReadLogoAsync(settings.LogoPath, ct),
            OrderNum = order.OrderNum,
            BusinessDateLabel = day?.BusinessDate.ToString("dd/MM/yyyy") ?? "",
            OrderTypeLabel = order.OrderType == OrderType.TakeAway ? "Take-away" : "Dine-in",
            TableLabel = order.DiningTable is null
                ? null
                : order.DiningTable.Area.Prefix + order.DiningTable.Name,
            AreaName = order.Area?.Name,
            TakenBy = takenBy,
            PrintedAtLocal = DateTime.Now,
            Entries = entries,
            SubtotalPaisa = order.SubtotalPaisa,
            DiscountPaisa = order.DiscountPaisa,
            DiscountLabel = Label("Discount", order.DiscountType, order.DiscountRate),
            ServiceChargePaisa = order.ServiceChargePaisa,
            ServiceChargeLabel = Label("Service charge", order.ServiceChargeType, order.ServiceChargeRate),
            TaxPaisa = order.TaxPaisa,
            TaxLabel = Label("Tax", order.TaxType, order.TaxRate),
            RoundingPaisa = order.RoundingAdjustmentPaisa,
            TotalPaisa = order.TotalPaisa,
            IsProforma = isProforma,
            IsReprint = isReprint,
            IsVoided = order.IsVoided
        };

        var language = new PrintLanguageOptions(
            printerConfig.LanguageFor(PrintRole.Bill),
            printerConfig.ShowSecondaryLanguage(PrintRole.Bill));

        return await printer.PrintAsync(BillSheetDocumentBuilder.Build(model, language), ct);
    }

    /// <summary>
    /// Deal components print on the bill, indented and unpriced, so the customer can see what
    /// they got. Flip to false for a terser receipt.
    /// </summary>
    private const bool ShowComponents = true;

    /// <summary>
    /// Groups bill lines that are the same thing at the same price, keeping each group where its
    /// first line was entered. A line with anything cancelled stays on its own, so its "[VOID]" or
    /// "(N cancelled)" still reads against the line it belongs to.
    /// </summary>
    private static List<List<OrderItem>> MergeRepeats(
        IReadOnlyList<OrderItem> lines, ICollection<OrderItem> all)
    {
        var groups = new List<List<OrderItem>>();

        foreach (var line in lines)
        {
            var match = Mergeable(line)
                ? groups.FirstOrDefault(g => Mergeable(g[0]) && SameLine(g[0], line, all))
                : null;

            if (match is null)
            {
                groups.Add([line]);
            }
            else
            {
                match.Add(line);
            }
        }

        return groups;
    }

    private static bool Mergeable(OrderItem line) => !line.IsVoided && line.VoidedQuantity == 0;

    private static bool SameLine(OrderItem a, OrderItem b, ICollection<OrderItem> all) =>
        a.LineType == b.LineType
        && a.MenuItemId == b.MenuItemId
        && a.MenuItemVariantId == b.MenuItemVariantId
        && a.DealId == b.DealId
        && a.ItemNameSnapshot == b.ItemNameSnapshot
        && a.ItemNameUrSnapshot == b.ItemNameUrSnapshot
        && a.VariantNameSnapshot == b.VariantNameSnapshot
        && a.VariantNameUrSnapshot == b.VariantNameUrSnapshot
        && a.DealNameSnapshot == b.DealNameSnapshot
        && a.DealNameUrSnapshot == b.DealNameUrSnapshot
        && a.UnitPricePaisa == b.UnitPricePaisa
        && (a.Notes?.Trim() ?? "") == (b.Notes?.Trim() ?? "")
        && (a.LineType != LineType.DealHeader || SameComponents(a, b, all));

    /// <summary>
    /// Components are stored multiplied by the deal's quantity, so they are compared per deal:
    /// a deal x1 and a deal x2 with the same contents are the same deal.
    /// </summary>
    private static bool SameComponents(OrderItem a, OrderItem b, ICollection<OrderItem> all)
    {
        var left = ComponentsOf(a, all);
        var right = ComponentsOf(b, all);

        return left.Count == right.Count
            && left.Zip(right).All(p =>
                Mergeable(p.First) && Mergeable(p.Second)
                && p.First.MenuItemId == p.Second.MenuItemId
                && p.First.MenuItemVariantId == p.Second.MenuItemVariantId
                && p.First.ItemNameSnapshot == p.Second.ItemNameSnapshot
                && p.First.ItemNameUrSnapshot == p.Second.ItemNameUrSnapshot
                && p.First.VariantNameSnapshot == p.Second.VariantNameSnapshot
                && p.First.VariantNameUrSnapshot == p.Second.VariantNameUrSnapshot
                && p.First.Quantity * b.Quantity == p.Second.Quantity * a.Quantity);
    }

    private static List<OrderItem> ComponentsOf(OrderItem header, ICollection<OrderItem> all) =>
        all.Where(c => c.LineType == LineType.DealComponent && c.ParentOrderItemId == header.Id)
            .OrderBy(c => c.LineNo)
            .ToList();

    /// <summary>A merged deal lists its contents once, with each component's quantities added up.</summary>
    private static IReadOnlyList<BillPrintComponent> MergeComponents(
        IReadOnlyList<OrderItem> headers,
        IReadOnlyDictionary<int, IReadOnlyList<BillPrintComponent>> components)
    {
        var first = components.GetValueOrDefault(headers[0].Id, []);

        if (headers.Count == 1) return first;

        return first
            .Select((c, i) => c with
            {
                Quantity = headers.Sum(h => components.GetValueOrDefault(h.Id, [])[i].Quantity)
            })
            .ToList();
    }

    // ---- helpers ----

    private async Task<PrintResult> PrintAsync(
        KotPrintModel model, PrinterConfig? target, CancellationToken ct)
    {
        var language = new PrintLanguageOptions(
            printerConfig.LanguageFor(PrintRole.Kot),
            printerConfig.ShowSecondaryLanguage(PrintRole.Kot));

        var result = await printer.PrintAsync(KotDocumentBuilder.Build(model, language), target, ct);

        if (!result.Succeeded)
        {
            logger.LogWarning(
                "KOT for order {OrderNum} batch {Batch} ({Kitchen}) did not print: {Error}",
                model.OrderNum, model.BatchNo, model.KitchenName ?? "default kitchen", result.Error);
        }

        return result;
    }

    /// <summary>
    /// One ticket per kitchen, each on that kitchen's printer. Every kitchen is tried even when
    /// an earlier one fails: a dead grill printer must not stop the tandoor getting its ticket.
    ///
    /// With no kitchens, or everything in the default kitchen, this is a single ticket with no
    /// kitchen name on the KOT printer — exactly what printed before kitchens existed.
    /// </summary>
    /// <param name="only">Restricts printing to these kitchens (null is the default kitchen).</param>
    private async Task<(PrintResult Print, IReadOnlyList<KotKitchenFailure> Failed)> PrintByKitchenAsync(
        AppDbContext db,
        CustomerOrder order,
        IReadOnlyList<OrderItem> lines,
        int batchNo,
        bool isCancellation,
        bool isReprint,
        IReadOnlyCollection<int?>? only,
        CancellationToken ct,
        bool isRestored = false,
        int? cancelledNow = null)
    {
        var groups = await GroupByKitchenAsync(db, lines, ct);

        if (only is not null)
        {
            groups = groups.Where(g => only.Contains(g.KitchenStationId)).ToList();
        }

        if (groups.Count == 0) return (PrintResult.Ok(), []);

        var takenBy = await WaiterNameAsync(db, order, ct);
        var failed = new List<KotKitchenFailure>();

        foreach (var group in groups)
        {
            var model = BuildKot(order, group.Lines, batchNo, takenBy, isCancellation, isReprint, isRestored, cancelledNow) with
            {
                KitchenName = group.KitchenName,
                KitchenStationId = group.KitchenStationId
            };

            var result = await PrintAsync(model, printerConfig.ForKitchen(group.KitchenStationId), ct);

            if (!result.Succeeded)
            {
                failed.Add(new KotKitchenFailure(
                    group.KitchenStationId, group.KitchenName, result.Error ?? "The printer didn't answer."));
            }
        }

        if (failed.Count == 0) return (PrintResult.Ok(), failed);

        // A single unnamed failure reads exactly as it did with one printer. Otherwise the kitchens
        // are named, so the counter knows which station is waiting on paper.
        var error = failed.Count == 1 && failed[0].KitchenName is null
            ? failed[0].Error
            : string.Join(" ", failed.Select(f => $"{f.Label}: {f.Error}"));

        return (PrintResult.Fail(error), failed);
    }

    private sealed record KitchenGroup(
        int? KitchenStationId, string? KitchenName, IReadOnlyList<OrderItem> Lines);

    /// <summary>
    /// Read off the menu item at print time rather than snapshotted on the line. Menu items are
    /// only ever soft-deleted, so the link always resolves; a line with no menu item (or one with
    /// no kitchen) belongs to the default kitchen, which comes first.
    /// </summary>
    private static async Task<List<KitchenGroup>> GroupByKitchenAsync(
        AppDbContext db, IReadOnlyList<OrderItem> lines, CancellationToken ct)
    {
        var menuItemIds = lines
            .Where(l => l.MenuItemId is not null)
            .Select(l => l.MenuItemId!.Value)
            .Distinct()
            .ToList();

        var rows = await db.Set<MenuItem>().AsNoTracking()
            .Where(i => menuItemIds.Contains(i.Id) && i.KitchenStationId != null)
            .Select(i => new
            {
                MenuItemId = i.Id,
                KitchenId = i.KitchenStationId!.Value,
                i.KitchenStation!.Name,
                i.KitchenStation.SortOrder
            })
            .ToListAsync(ct);

        // Two lookups, so the grouping key is the kitchen id alone. Keying on a per-item row
        // put every dish on its own ticket, and split a deal's components across tickets.
        var kitchenOf = rows.ToDictionary(r => r.MenuItemId, r => r.KitchenId);

        var kitchens = rows
            .GroupBy(r => r.KitchenId)
            .ToDictionary(g => g.Key, g => (g.First().Name, g.First().SortOrder));

        return lines
            .GroupBy(l => l.MenuItemId is { } id && kitchenOf.TryGetValue(id, out var kitchenId)
                ? kitchenId
                : (int?)null)
            .OrderBy(g => g.Key is null ? 0 : 1)
            .ThenBy(g => g.Key is { } id ? kitchens[id].SortOrder : 0)
            .ThenBy(g => g.Key ?? 0)
            .Select(g => new KitchenGroup(
                g.Key,
                g.Key is { } id ? kitchens[id].Name : null,
                g.ToList()))
            .ToList();
    }

    private static KotPrintModel BuildKot(
        CustomerOrder order,
        IReadOnlyList<OrderItem> lines,
        int batchNo,
        string takenBy,
        bool isCancellation,
        bool isReprint,
        bool isRestored = false,
        int? cancelledNow = null)
    {
        var headers = order.Items
            .Where(l => l.LineType == LineType.DealHeader)
            .ToDictionary(l => l.Id);

        // Deal headers carry nothing cookable, so the kitchen sees the components — but grouped
        // under one copy of the deal's name rather than with the name repeated on every
        // component, which is what the flat list used to produce.
        var plain = new List<(int LineNo, KotPrintEntry Entry)>();
        var deals = new Dictionary<int, (int LineNo, OrderItem Header, List<KotPrintEntry> Components)>();

        foreach (var line in lines
            .Where(l => l.LineType != LineType.DealHeader)
            .OrderBy(l => l.LineNo))
        {
            var entry = new KotPrintEntry
            {
                // On a cancellation slip this has to be what is being *taken off*, not what the
                // line holds. A partial cancel says "one fewer roti"; a whole-line void says the
                // full quantity. An order-level cancel says what the kitchen is still making —
                // units cancelled earlier were already stopped by their own slip.
                Quantity = isCancellation && !line.IsVoided && line.VoidedQuantity > 0
                    ? order.Status == OrderStatus.Cancelled
                        ? line.Quantity - line.VoidedQuantity
                        // This void's units, when the caller knows them. VoidedQuantity is the
                        // running total, and the earlier units already had their own slip.
                        : cancelledNow ?? line.VoidedQuantity
                    // A restored ticket asks for what is still on the bill, not what was first
                    // ordered: units cancelled before the order was are not to be remade.
                    : isRestored
                        ? line.Quantity - line.VoidedQuantity
                        : line.Quantity,
                Name = line.ItemNameSnapshot ?? "",
                NameUr = line.ItemNameUrSnapshot,
                VariantName = line.VariantNameSnapshot,
                VariantNameUr = line.VariantNameUrSnapshot,
                Notes = line.Notes
            };

            if (line.ParentOrderItemId is { } parentId && headers.TryGetValue(parentId, out var header))
            {
                if (!deals.TryGetValue(parentId, out var group))
                {
                    group = (header.LineNo, header, []);
                    deals[parentId] = group;
                }

                group.Components.Add(entry);
                continue;
            }

            plain.Add((line.LineNo, entry));
        }

        // Back into the waiter's entry order, so a deal sits where it was added rather than
        // being swept to the end of the ticket.
        var entries = plain
            .Concat(deals.Values.Select(d => (d.LineNo, Entry: new KotPrintEntry
            {
                Quantity = d.Header.Quantity,
                Name = d.Header.DealNameSnapshot ?? "",
                NameUr = d.Header.DealNameUrSnapshot,
                Components = d.Components
            })))
            .OrderBy(x => x.LineNo)
            .Select(x => x.Entry)
            .ToList();

        return new KotPrintModel
        {
            OrderNum = order.OrderNum,
            BatchNo = batchNo,
            OrderTypeLabel = order.OrderType == OrderType.TakeAway ? "Take-away" : "Dine-in",
            TableLabel = order.DiningTable is null
                ? null
                : order.DiningTable.Area.Prefix + order.DiningTable.Name,
            AreaName = order.Area?.Name,
            TakenBy = takenBy,
            PrintedAtLocal = DateTime.Now,
            OrderNotes = order.Notes,
            IsCancellation = isCancellation,
            IsReprint = isReprint,
            IsRestored = isRestored,
            Entries = entries
        };
    }

    private static async Task<CustomerOrder?> LoadForPrintAsync(
        AppDbContext db, int orderId, CancellationToken ct) =>
        await db.Set<CustomerOrder>().AsNoTracking()
            .Include(o => o.Items)
            .Include(o => o.Area)
            .Include(o => o.DiningTable).ThenInclude(t => t!.Area)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);

    private static string? Label(string name, ChargeType type, decimal? rate) =>
        type == ChargeType.Percent && rate is not null
            ? $"{name} ({rate.Value:0.##}%)"
            : name;

    private async Task<byte[]?> ReadLogoAsync(string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        try
        {
            var resolved = ResolveMediaPath(path);

            if (!File.Exists(resolved))
            {
                // Said out loud. A logo that silently never prints looks like a printing bug
                // and is almost always a path that did not resolve.
                logger.LogWarning(
                    "Logo is set to {Path} but there is no file at {Resolved}; "
                    + "the bill will print without it", path, resolved);

                return null;
            }

            return await File.ReadAllBytesAsync(resolved, ct);
        }
        catch (Exception ex)
        {
            // A missing logo is not a reason to fail a bill.
            logger.LogWarning(ex, "Couldn't read the logo at {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// Stored image paths are relative to the media root, not to the working directory, which is
    /// what the raw value used to be tested against.
    ///
    /// Also accepts a value that is already absolute, and one carrying the public request prefix,
    /// so a settings row written by hand or by an older build still resolves.
    /// </summary>
    private string ResolveMediaPath(string path)
    {
        if (Path.IsPathRooted(path)) return path;

        var relative = path
            .Replace('/', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar);

        var prefix = images.Value.RequestPath?.Trim('/', '\\');

        if (!string.IsNullOrEmpty(prefix)
            && relative.StartsWith(prefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            relative = relative[(prefix.Length + 1)..];
        }

        return Path.Combine(images.Value.RootPath, relative);
    }

    private static async Task<string> ResolveNameAsync(
        AppDbContext db, string userId, CancellationToken ct) =>
        await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.UserName)
            .FirstOrDefaultAsync(ct) ?? "";

    /// <summary>
    /// The name the KOT and bill print, by the rule in <see cref="OrderWaiterName"/>. The setting
    /// is read at print time, so a reprint follows it as it is now.
    /// </summary>
    private static async Task<string> WaiterNameAsync(
        AppDbContext db, CustomerOrder order, CancellationToken ct)
    {
        var creator = await ResolveNameAsync(db, order.TakenByUserId, ct);

        var assigned = order.AssignedWaiterUserId is { } waiterId
            ? await ResolveNameAsync(db, waiterId, ct)
            : null;

        var assignOn = await db.Set<RestaurantSettings>().AsNoTracking()
            .Where(s => s.Id == 1)
            .Select(s => s.AssignWaiterToOrders)
            .FirstOrDefaultAsync(ct);

        var creatorIsWaiter = (await OrderWaiterName.WaiterIdsAsync(db, [order.TakenByUserId], ct))
            .Contains(order.TakenByUserId);

        return OrderWaiterName.For(assigned, creator, creatorIsWaiter, assignOn);
    }
}
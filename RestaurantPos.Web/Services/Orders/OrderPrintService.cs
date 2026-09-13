using Microsoft.EntityFrameworkCore;
using RestaurantPos.Data;
using RestaurantPos.Data.Entities;
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Services.Inventory;
using RestaurantPos.Web.Services.Printing;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>Result of a KOT batch: what was stamped, and whether it reached the printer.</summary>
/// <summary>
/// What a dispatch did. <paramref name="LineCount"/> is everything stamped;
/// <paramref name="KitchenLineCount"/> is the subset that reached paper.
/// </summary>
public sealed record KotOutcome(
    bool Stamped, int BatchNo, int LineCount, int KitchenLineCount, PrintResult Print)
{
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

        var takenBy = await ResolveNameAsync(db, order.TakenByUserId, ct);
        var model = BuildKot(order, forKitchen, batchNo, takenBy, isCancellation: false, isReprint: false);

        var print = await PrintAsync(model, ct);

        return new KotOutcome(true, batchNo, pending.Count, forKitchen.Count, print);
    }

    /// <summary>
    /// Reprints an earlier batch verbatim. Marked as a reprint on the paper so nobody cooks it
    /// twice. Pure read — no stamping, no state change.
    /// </summary>
    public async Task<PrintResult> ReprintKotAsync(
        int orderId, int batchNo, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var order = await LoadForPrintAsync(db, orderId, ct);
        if (order is null) return PrintResult.Fail("That order no longer exists.");

        var lines = order.Items
            .Where(l => l.KotBatchNo == batchNo && !l.IsVoided && l.SendsToKitchen)
            .OrderBy(l => l.LineNo)
            .ToList();

        if (lines.Count == 0) return PrintResult.Fail("There's nothing in that batch for the kitchen.");

        var takenBy = await ResolveNameAsync(db, order.TakenByUserId, ct);

        return await PrintAsync(
            BuildKot(order, lines, batchNo, takenBy, isCancellation: false, isReprint: true), ct);
    }

    /// <summary>
    /// The cancellation slip. This is the step people forget, and it is the difference between
    /// the software working and the food still arriving at a table that cancelled it.
    /// </summary>
    public async Task<PrintResult> PrintCancellationAsync(
        int orderId, IReadOnlyCollection<int> orderItemIds, CancellationToken ct = default)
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

        var takenBy = await ResolveNameAsync(db, order.TakenByUserId, ct);
        var batchNo = lines.Max(l => l.KotBatchNo) ?? 0;

        return await PrintAsync(
            BuildKot(order, lines, batchNo, takenBy, isCancellation: true, isReprint: false), ct);
    }

    /// <summary>Cancelling a whole order after the kitchen has seen it.</summary>
    public async Task<PrintResult> PrintOrderCancellationAsync(
        int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var printed = await db.Set<OrderItem>().AsNoTracking()
            .Where(l => l.OrderId == orderId && l.KotPrintedAtUtc != null && l.SendsToKitchen)
            .Select(l => l.Id)
            .ToListAsync(ct);

        return printed.Count == 0
            ? PrintResult.Ok()
            : await PrintCancellationAsync(orderId, printed, ct);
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

        var takenBy = await ResolveNameAsync(db, order.TakenByUserId, ct);

        var lines = order.Items
            .Where(l => l.LineType != LineType.DealComponent || ShowComponents)
            .OrderBy(l => l.LineNo)
            .Select(l => new BillPrintLine
            {
                Quantity = l.Quantity,

                // Snapshots, always. A reprint carries the name the bill was printed with, even
                // after the dish has been renamed or the size deleted.
                Name = l.LineType == LineType.DealHeader
                    ? l.DealNameSnapshot ?? ""
                    : l.ItemNameSnapshot ?? "",
                NameUr = l.ItemNameUrSnapshot,
                VariantName = l.LineType == LineType.DealHeader ? null : l.VariantNameSnapshot,
                UnitPricePaisa = l.UnitPricePaisa,
                LineTotalPaisa = l.TotalPricePaisa,
                IsDealHeader = l.LineType == LineType.DealHeader,
                IsDealComponent = l.LineType == LineType.DealComponent,
                IsVoided = l.IsVoided,
                VoidedQuantity = l.VoidedQuantity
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
            Lines = lines,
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

        return await printer.PrintAsync(BillDocumentBuilder.Build(model, language), ct);
    }

    /// <summary>
    /// Deal components print on the bill, indented and unpriced, so the customer can see what
    /// they got. Flip to false for a terser receipt.
    /// </summary>
    private const bool ShowComponents = true;

    // ---- helpers ----

    private async Task<PrintResult> PrintAsync(KotPrintModel model, CancellationToken ct)
    {
        var language = new PrintLanguageOptions(
            printerConfig.LanguageFor(PrintRole.Kot),
            printerConfig.ShowSecondaryLanguage(PrintRole.Kot));

        var result = await printer.PrintAsync(KotDocumentBuilder.Build(model, language), ct);

        if (!result.Succeeded)
        {
            logger.LogWarning(
                "KOT for order {OrderNum} batch {Batch} did not print: {Error}",
                model.OrderNum, model.BatchNo, result.Error);
        }

        return result;
    }

    private static KotPrintModel BuildKot(
        CustomerOrder order,
        IReadOnlyList<OrderItem> lines,
        int batchNo,
        string takenBy,
        bool isCancellation,
        bool isReprint)
    {
        var headers = order.Items
            .Where(l => l.LineType == LineType.DealHeader)
            .ToDictionary(l => l.Id, l => l.DealNameSnapshot);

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

            // Deal headers carry nothing cookable, so the kitchen sees the components instead,
            // grouped under the deal name.
            Lines = lines
                .Where(l => l.LineType != LineType.DealHeader)
                .Select(l => new KotPrintLine
                {
                    // On a cancellation slip this has to be what is being *taken off*, not what
                    // the line holds. A partial cancel says "one fewer roti"; a whole-line void
                    // and an order-level cancel both say the full quantity, which is what these
                    // two fallbacks give.
                    Quantity = isCancellation && !l.IsVoided && l.VoidedQuantity > 0
                        ? l.VoidedQuantity
                        : l.Quantity,
                    Name = l.ItemNameSnapshot ?? "",
                    NameUr = l.ItemNameUrSnapshot,
                    VariantName = l.VariantNameSnapshot,
                    Notes = l.Notes,
                    DealName = l.ParentOrderItemId is not null
                        ? headers.GetValueOrDefault(l.ParentOrderItemId.Value)
                        : null
                })
                .ToList()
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
            return File.Exists(path) ? await File.ReadAllBytesAsync(path, ct) : null;
        }
        catch (Exception ex)
        {
            // A missing logo is not a reason to fail a bill.
            logger.LogWarning(ex, "Couldn't read the logo at {Path}", path);
            return null;
        }
    }

    private static async Task<string> ResolveNameAsync(
        AppDbContext db, string userId, CancellationToken ct) =>
        await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.UserName)
            .FirstOrDefaultAsync(ct) ?? "";
}
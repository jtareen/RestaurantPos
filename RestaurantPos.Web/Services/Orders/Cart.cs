namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// The cart a page holds while an order is being assembled or edited.
///
/// Entirely in memory. Nothing reaches the database until the page saves, so a half-built order
/// never exists as a row and a waiter who walks away from a table leaves nothing behind.
///
/// Two kinds of line live here together. Ones the kitchen has printed are loaded read-only and
/// can only be voided — a separate call, because it has to print a cancellation slip. Everything
/// else is freely edited and reconciled in one save.
/// </summary>
public sealed class Cart
{
    private readonly List<CartLine> _lines = [];
    private string _savedSignature = "";

    public IReadOnlyList<CartLine> Lines => _lines;

    /// <summary>Voided lines never appear here — the query filters them out before loading.</summary>
    public int SubtotalPaisa => _lines.Sum(l => l.LineTotalPaisa);

    public int ItemCount => _lines.Sum(l => l.Quantity);

    public bool IsEmpty => _lines.Count == 0;

    /// <summary>True once the cart differs from what was last loaded or saved.</summary>
    public bool IsDirty => Signature() != _savedSignature;

    /// <summary>Drives the quantity badge on a menu tile, printed lines included.</summary>
    public int QuantityForVariant(int variantId) =>
        _lines.Where(l => l.Kind == CartLineKind.Item && l.VariantId == variantId).Sum(l => l.Quantity);

    /// <summary>Total across every size of one dish, so a tile badge counts Half and Full together.</summary>
    public int QuantityForItem(int menuItemId) =>
        _lines.Where(l => l.Kind == CartLineKind.Item && l.MenuItemId == menuItemId).Sum(l => l.Quantity);

    public int QuantityForDeal(int dealId) =>
        _lines.Where(l => l.Kind == CartLineKind.Deal && l.DealId == dealId).Sum(l => l.Quantity);

    // ---- building ----

    /// <summary>
    /// Adds one, or raises the quantity of a matching line that has not gone to the kitchen yet.
    /// Tapping a tile five times is five of that dish on one row, not five rows.
    ///
    /// A printed line is never merged into: its quantity is frozen, so a repeat tap has to start
    /// a fresh row that the kitchen will see as a new addition.
    /// </summary>
    public void Add(CartLine line)
    {
        var existing = _lines.FirstOrDefault(
            l => !l.IsPrinted && l.Key == line.Key && string.IsNullOrEmpty(l.Notes));

        if (existing is not null)
        {
            existing.Quantity += line.Quantity;
            return;
        }

        _lines.Add(line);
    }

    public void SetQuantity(CartLine line, int quantity)
    {
        if (line.IsPrinted) return;

        if (quantity <= 0)
        {
            Remove(line);
            return;
        }

        line.Quantity = Math.Min(quantity, 999);
    }

    public void Remove(CartLine line)
    {
        if (line.IsPrinted) return;

        _lines.Remove(line);
    }

    public void SetNotes(CartLine line, string? notes)
    {
        if (line.IsPrinted) return;

        line.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
    }

    public void Clear() => _lines.Clear();

    // ---- loading ----

    /// <summary>
    /// Replaces the contents with what is currently saved and resets the dirty flag. Called on
    /// open and again after every successful save, so the two stay in step.
    /// </summary>
    public void Load(IEnumerable<CartLine> lines)
    {
        _lines.Clear();
        _lines.AddRange(lines);
        MarkSaved();
    }

    public void MarkSaved() => _savedSignature = Signature();

    private string Signature() =>
        string.Join('|', _lines.Select(l => $"{l.OrderItemId}:{l.Key}:{l.Quantity}:{l.Notes}"));

    /// <summary>
    /// Turns saved order lines into cart lines. Deal headers come through carrying their
    /// components as labels; the components themselves are not editable rows.
    /// </summary>
    public static IReadOnlyList<CartLine> FromOrderLines(IReadOnlyList<OrderLineRow> lines)
    {
        var components = lines
            .Where(l => l.IsComponent && l.ParentOrderItemId is not null)
            .GroupBy(l => l.ParentOrderItemId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(c => $"{c.Quantity} x {c.DisplayName}").ToList());

        return lines
            .Where(l => !l.IsComponent && !l.IsVoided)
            .OrderBy(l => l.LineNo)
            .Select(l => new CartLine
            {
                Kind = l.DealId is not null ? CartLineKind.Deal : CartLineKind.Item,
                OrderItemId = l.Id,
                VariantId = l.MenuItemVariantId,
                MenuItemId = l.MenuItemId,
                DealId = l.DealId,
                DisplayName = l.DisplayName,
                NameUr = l.NameUr,
                VariantName = l.VariantName,
                UnitPricePaisa = l.UnitPricePaisa,
                Quantity = l.Quantity,
                VoidedQuantity = l.VoidedQuantity,
                Notes = l.Notes,
                IsPrinted = l.IsPrinted,
                ComponentLabels = components.GetValueOrDefault(l.Id, [])
            })
            .ToList();
    }
}
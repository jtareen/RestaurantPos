namespace RestaurantPos.Data.Entities;

/// <summary>
/// A step an order passes through after it has been sent to the kitchen.
///
/// This exists because the number of steps is a property of the restaurant, not of the software.
/// A dhaba punches an order and serves it — one step. A sit-down place wants Preparing, Ready and
/// Served so the owner can see where the evening is bottlenecked. Neither is more correct, so
/// neither belongs in an enum.
///
/// What is deliberately *not* here: pending, completed and cancelled. Those three carry
/// invariants the database enforces — no KOT and no stock deduction before leaving pending, a
/// frozen bill at completed, a freed table at cancelled — and <c>ux_open_order_per_table</c> and
/// <c>ix_order_status</c> both filter on their names in raw SQL. Making them configurable would
/// mean no check constraint could be written at all.
///
/// A stage carries no invariant whatsoever. Moving between stages changes a status column and
/// nothing else: no printing, no stock, no money. That is exactly what makes an arbitrary number
/// of them safe.
/// </summary>
public class OrderStage
{
    public int Id { get; set; }

    /// <summary>Shown as the board's column heading. "Punched", "In the kitchen", "Ready".</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Optional line under the column heading. The current board hard-codes these ("Being
    /// cooked", "Waiting to go out"); once stages are the owner's, so is the wording.
    /// </summary>
    public string? Hint { get; set; }

    /// <summary>Left-to-right order on the board, and the order advancing walks through.</summary>
    public int SortOrder { get; set; }

    /// <summary>
    /// Soft delete. A stage that has ever held an order can never be hard-deleted — historical
    /// orders point at it — so deactivating is how one is retired.
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Whether a waiter can move an order out of this stage from their own list.
    ///
    /// Encodes what is currently hard-coded as "the owner marks ready, the waiter marks served":
    /// the steps a waiter performs are the ones they can advance. With stages configurable, that
    /// rule has to be data too, or a restaurant that renames its stages loses it.
    /// </summary>
    public bool WaitersMayAdvance { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}
using RestaurantPos.Data.Enums;
using RestaurantPos.Web.Components.Common;
using RestaurantPos.Web.Services.Printing;

namespace RestaurantPos.Web.Services.Orders;

/// <summary>
/// Who answers for an order's money: a waiter, or a counter (an owner or manager who punched an
/// order nobody was assigned to). Keyed on the user id rather than the name, because two people
/// can share a name and their cash must never be added together. Worked out by
/// <see cref="OrderWaiterName.GroupKeyFor"/>.
/// </summary>
public sealed record SettlementGroupKey(string UserId, bool IsCounter)
{
    /// <summary>The group's name, with the "Counter:" wording left to the one rule that owns it.</summary>
    public string DisplayName(string userName) =>
        IsCounter ? OrderWaiterName.For(null, userName, creatorIsWaiter: false, assignOn: true) : userName;
}

/// <summary>One order inside a settlement group.</summary>
public sealed record SettlementOrderRow(
    int Id,
    int OrderNum,
    DateTime CreatedAtUtc,
    OrderType OrderType,
    string PlacementLabel,
    int TotalPaisa,
    OrderStatus Status,
    int? OrderStageId,
    string? StageName,
    bool IsVoided,
    bool HasLines)
{
    /// <summary>
    /// Exactly what payment at the till accepts: sent to the kitchen, at any stage, with
    /// something left on it to pay for.
    /// </summary>
    public bool IsSettleable => Status == OrderStatus.InProgress && HasLines;

    /// <summary>Paid and still standing. A voided sale is not money in hand.</summary>
    public bool IsPaid => Status == OrderStatus.Completed && !IsVoided;

    public string TotalText => Money.Format(TotalPaisa);
}

public sealed record SettlementGroup(
    SettlementGroupKey Key,
    string Name,
    IReadOnlyList<SettlementOrderRow> Orders)
{
    public IReadOnlyList<SettlementOrderRow> Settleable => Orders.Where(o => o.IsSettleable).ToList();

    public int UnpaidCount => Orders.Count(o => o.IsSettleable);

    public int UnpaidPaisa => Orders.Where(o => o.IsSettleable).Sum(o => o.TotalPaisa);

    public int PaidCount => Orders.Count(o => o.IsPaid);

    public int PaidPaisa => Orders.Where(o => o.IsPaid).Sum(o => o.TotalPaisa);

    /// <summary>Never sent to the kitchen, so not yet anything to collect.</summary>
    public int PendingCount => Orders.Count(o => o.Status == OrderStatus.Pending);
}

/// <summary>The open business day, split by who answers for the money.</summary>
public sealed record SettlementBoard(
    int BusinessDayId,
    DateOnly BusinessDate,
    IReadOnlyList<SettlementGroup> Groups);

/// <summary>An order that was in the confirmed total but did not get marked paid.</summary>
public sealed record SettlementFailure(SettlementOrderRow Order, string Reason);

/// <summary>
/// What one press of Settle did. The slip and the message are built from this, so the paper only
/// ever lists orders that were actually marked paid.
/// </summary>
public sealed record SettlementOutcome(
    SettlementGroupKey Key,
    string Name,
    DateOnly BusinessDate,
    DateTime SettledAtLocal,
    string ReceivedBy,
    IReadOnlyList<SettlementOrderRow> Settled,
    IReadOnlyList<SettlementFailure> Failed,
    PrintResult Print)
{
    public int CollectedPaisa => Settled.Sum(o => o.TotalPaisa);
}

/// <summary>Everything the settlement slip prints. Every figure arrives computed.</summary>
public sealed record SettlementSlip(
    string RestaurantName,
    string? Address,
    SettlementOutcome Outcome);

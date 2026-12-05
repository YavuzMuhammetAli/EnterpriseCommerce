namespace EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

/// <summary>
/// The legal status transitions as one table (ADR-037 section 3). Actions that keep the status
/// (<see cref="FulfillmentAction.RegisterShipment"/>, <see cref="FulfillmentAction.UpdateTracking"/>) are listed with the
/// same status on both sides. <see cref="FulfillmentAction.Close"/> is legal from the three pre-dispatch statuses only:
/// after dispatch a closure flags an intervention and changes no status.
/// </summary>
public static class FulfillmentTransitionTable
{
    private static readonly IReadOnlyDictionary<(FulfillmentStatus From, FulfillmentAction Action), FulfillmentStatus> Legal =
        new Dictionary<(FulfillmentStatus, FulfillmentAction), FulfillmentStatus>
        {
            [(FulfillmentStatus.Pending, FulfillmentAction.StartPreparation)] = FulfillmentStatus.Preparing,
            [(FulfillmentStatus.Preparing, FulfillmentAction.MarkPacked)] = FulfillmentStatus.Packed,
            [(FulfillmentStatus.Packed, FulfillmentAction.RegisterShipment)] = FulfillmentStatus.Packed,
            [(FulfillmentStatus.Packed, FulfillmentAction.UpdateTracking)] = FulfillmentStatus.Packed,
            [(FulfillmentStatus.Shipped, FulfillmentAction.UpdateTracking)] = FulfillmentStatus.Shipped,
            [(FulfillmentStatus.Packed, FulfillmentAction.Dispatch)] = FulfillmentStatus.Shipped,
            [(FulfillmentStatus.Shipped, FulfillmentAction.ConfirmDelivery)] = FulfillmentStatus.Delivered,
            [(FulfillmentStatus.Pending, FulfillmentAction.Close)] = FulfillmentStatus.Cancelled,
            [(FulfillmentStatus.Preparing, FulfillmentAction.Close)] = FulfillmentStatus.Cancelled,
            [(FulfillmentStatus.Packed, FulfillmentAction.Close)] = FulfillmentStatus.Cancelled,
        };

    /// <summary>Every legal (status, action) pair with its target status.</summary>
    public static IEnumerable<(FulfillmentStatus From, FulfillmentAction Action, FulfillmentStatus To)> All =>
        Legal.Select(pair => (pair.Key.From, pair.Key.Action, pair.Value));

    public static bool TryGetTarget(FulfillmentStatus from, FulfillmentAction action, out FulfillmentStatus target) =>
        Legal.TryGetValue((from, action), out target);

    public static bool IsTerminal(FulfillmentStatus status) => status is FulfillmentStatus.Delivered or FulfillmentStatus.Cancelled;
}

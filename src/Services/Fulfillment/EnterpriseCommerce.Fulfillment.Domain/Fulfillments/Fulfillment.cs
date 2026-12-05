using EnterpriseCommerce.Fulfillment.Domain.Common;

namespace EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

/// <summary>What <see cref="Fulfillment.ApplyClosure"/> did.</summary>
public enum ClosureEffect
{
    /// <summary>Before dispatch: the fulfillment is now <see cref="FulfillmentStatus.Cancelled"/>.</summary>
    Cancelled,

    /// <summary>After dispatch: the status is unchanged and the intervention flag was set.</summary>
    InterventionFlagged,

    /// <summary>Already cancelled or already flagged: nothing changed.</summary>
    NoOp,
}

/// <summary>
/// The fulfillment of one confirmed order (ADR-037 section 2): immutable lines, at most one shipment, an append-only
/// history and a version that increases with every change. Every mutator is an idempotent state transition: a repeat
/// whose target already holds changes nothing (no version, no history, no event), and an illegal one changes nothing
/// and says why. The aggregate never reads a clock: the caller passes the database time.
/// </summary>
public sealed class Fulfillment : IHasDomainEvents
{
    private readonly List<FulfillmentLine> _lines = [];
    private readonly List<FulfillmentTransition> _transitions = [];
    private readonly List<IDomainEvent> _domainEvents = [];

    private Fulfillment(Guid id, OrderSnapshot snapshot, string? correlationId, DateTimeOffset now)
    {
        Id = id;
        TenantId = snapshot.TenantId;
        OrderId = snapshot.OrderId;
        OrderNumber = snapshot.OrderNumber;
        CustomerSubject = snapshot.CustomerSubject;
        Currency = snapshot.Currency;
        OrderConfirmedAt = snapshot.ConfirmedAt;
        Status = FulfillmentStatus.Pending;
        Version = 1;
        CreatedAt = now;
        UpdatedAt = now;
        _lines = [.. snapshot.Lines.Select(line => new FulfillmentLine(line))];
        _transitions.Add(new FulfillmentTransition(FulfillmentAction.Create, null, FulfillmentStatus.Pending, Actor.System, correlationId, now, null));
        _domainEvents.Add(new FulfillmentCreated(Id, TenantId, OrderId, OrderNumber, _lines.Count, Version, now));
    }

    /// <summary>For the persistence layer only.</summary>
    private Fulfillment()
    {
        OrderNumber = string.Empty;
        CustomerSubject = string.Empty;
        Currency = string.Empty;
    }

    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public Guid OrderId { get; private set; }

    public string OrderNumber { get; private set; }

    /// <summary>Order's customer subject: kept to authorize the customer's read, never returned to a merchant or published.</summary>
    public string CustomerSubject { get; private set; }

    public string Currency { get; private set; }

    public DateTimeOffset OrderConfirmedAt { get; private set; }

    public FulfillmentStatus Status { get; private set; }

    /// <summary>Starts at 1 and increases by one with every change. It is the <c>ETag</c> and the concurrency token.</summary>
    public int Version { get; private set; }

    public bool InterventionRequired { get; private set; }

    /// <summary>The closing Order event's type, once an intervention is flagged.</summary>
    public string? InterventionReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public IReadOnlyList<FulfillmentLine> Lines => _lines;

    public Shipment? Shipment { get; private set; }

    public IReadOnlyList<FulfillmentTransition> Transitions => _transitions;

    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents;

    public void ClearDomainEvents() => _domainEvents.Clear();

    /// <summary>Creates the fulfillment of a confirmed order: <see cref="FulfillmentStatus.Pending"/>, version 1, with its first history row.</summary>
    public static Fulfillment Create(Guid id, OrderSnapshot snapshot, string? correlationId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A fulfillment needs an ID.", nameof(id));
        }

        return new Fulfillment(id, snapshot, correlationId, now);
    }

    /// <summary>
    /// The pure check of an action against the current state, in the order of ADR-037 section 8: a repeat whose target
    /// already holds first, then the transition's legality. It changes nothing.
    /// </summary>
    /// <param name="action">A merchant action: start, pack, register, update tracking, dispatch or confirm delivery.</param>
    /// <param name="draft">The shipment draft of <see cref="FulfillmentAction.RegisterShipment"/>.</param>
    /// <param name="trackingReference">The reference of <see cref="FulfillmentAction.UpdateTracking"/>.</param>
    public TransitionCheck Check(FulfillmentAction action, ShipmentDraft? draft = null, string? trackingReference = null)
    {
        switch (action)
        {
            case FulfillmentAction.StartPreparation:
                return Status == FulfillmentStatus.Preparing ? TransitionCheck.AlreadyInEffect : Legal(action);

            case FulfillmentAction.MarkPacked:
                return Status == FulfillmentStatus.Packed ? TransitionCheck.AlreadyInEffect : Legal(action);

            case FulfillmentAction.RegisterShipment:
                ArgumentNullException.ThrowIfNull(draft);
                if (Status == FulfillmentStatus.Packed && Shipment is { Status: ShipmentStatus.Registered } current && current.Matches(draft))
                {
                    return TransitionCheck.AlreadyInEffect;
                }

                return Status == FulfillmentStatus.Packed && Shipment is { Status: not ShipmentStatus.Registered }
                    ? TransitionCheck.InvalidTransition
                    : Legal(action);

            case FulfillmentAction.UpdateTracking:
                ArgumentException.ThrowIfNullOrEmpty(trackingReference);
                if (Legal(action) != TransitionCheck.Allowed)
                {
                    return TransitionCheck.InvalidTransition;
                }

                if (Shipment is null)
                {
                    return TransitionCheck.ShipmentRequired;
                }

                if (Shipment.Status == ShipmentStatus.Delivered)
                {
                    return TransitionCheck.InvalidTransition;
                }

                return string.Equals(Shipment.TrackingReference, trackingReference, StringComparison.Ordinal)
                    ? TransitionCheck.AlreadyInEffect
                    : TransitionCheck.Allowed;

            case FulfillmentAction.Dispatch:
                if (Status == FulfillmentStatus.Shipped)
                {
                    return TransitionCheck.AlreadyInEffect;
                }

                if (Legal(action) != TransitionCheck.Allowed)
                {
                    return TransitionCheck.InvalidTransition;
                }

                return Shipment is { Status: ShipmentStatus.Registered } ? TransitionCheck.Allowed : TransitionCheck.ShipmentRequired;

            case FulfillmentAction.ConfirmDelivery:
                return Status == FulfillmentStatus.Delivered ? TransitionCheck.AlreadyInEffect : Legal(action);

            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, "Only merchant actions are checked.");
        }
    }

    /// <summary><see cref="FulfillmentStatus.Pending"/> to <see cref="FulfillmentStatus.Preparing"/>. Emits no event.</summary>
    public TransitionCheck StartPreparation(Actor actor, string? correlationId, DateTimeOffset now) =>
        Apply(Check(FulfillmentAction.StartPreparation), FulfillmentAction.StartPreparation, actor, correlationId, now, null, null);

    /// <summary><see cref="FulfillmentStatus.Preparing"/> to <see cref="FulfillmentStatus.Packed"/>. Emits no event.</summary>
    public TransitionCheck MarkPacked(Actor actor, string? correlationId, DateTimeOffset now) =>
        Apply(Check(FulfillmentAction.MarkPacked), FulfillmentAction.MarkPacked, actor, correlationId, now, null, null);

    /// <summary>Registers the shipment, or amends a <see cref="ShipmentStatus.Registered"/> one, while packed. Emits no event.</summary>
    public TransitionCheck RegisterShipment(ShipmentDraft draft, Actor actor, string? correlationId, DateTimeOffset now)
    {
        var check = Check(FulfillmentAction.RegisterShipment, draft);
        return Apply(check, FulfillmentAction.RegisterShipment, actor, correlationId, now, null, () =>
        {
            if (Shipment is null)
            {
                Shipment = new Shipment(draft, now);
            }
            else
            {
                Shipment.Amend(draft, now);
            }
        });
    }

    /// <summary>Replaces the tracking reference of a shipment that is not delivered. Emits no event.</summary>
    public TransitionCheck UpdateTracking(string trackingReference, Actor actor, string? correlationId, DateTimeOffset now)
    {
        var check = Check(FulfillmentAction.UpdateTracking, trackingReference: trackingReference);
        return Apply(check, FulfillmentAction.UpdateTracking, actor, correlationId, now, null, () => Shipment!.ReplaceTracking(trackingReference, now));
    }

    /// <summary><see cref="FulfillmentStatus.Packed"/> with a registered shipment to <see cref="FulfillmentStatus.Shipped"/>. Emits <see cref="ShipmentDispatched"/>.</summary>
    public TransitionCheck Dispatch(Actor actor, string? correlationId, DateTimeOffset now)
    {
        var check = Check(FulfillmentAction.Dispatch);
        return Apply(check, FulfillmentAction.Dispatch, actor, correlationId, now, null, () =>
        {
            Shipment!.Dispatch(now);
            _domainEvents.Add(new ShipmentDispatched(
                Id, TenantId, OrderId, OrderNumber, Shipment.ProviderKind, Shipment.CarrierName, Shipment.TrackingReference, Version + 1, now));
        });
    }

    /// <summary><see cref="FulfillmentStatus.Shipped"/> to <see cref="FulfillmentStatus.Delivered"/>. Emits <see cref="FulfillmentDelivered"/>.</summary>
    public TransitionCheck ConfirmDelivery(Actor actor, string? correlationId, DateTimeOffset now)
    {
        var check = Check(FulfillmentAction.ConfirmDelivery);
        return Apply(check, FulfillmentAction.ConfirmDelivery, actor, correlationId, now, null, () =>
        {
            Shipment!.Deliver(now);
            _domainEvents.Add(new FulfillmentDelivered(Id, TenantId, OrderId, OrderNumber, Version + 1, now));
        });
    }

    /// <summary>
    /// Order closed the order (ADR-037 section 6). Before dispatch the fulfillment is cancelled and
    /// <see cref="FulfillmentCancelled"/> is emitted. After dispatch nothing changes except the intervention flag, and
    /// no event is emitted. A repeat changes nothing.
    /// </summary>
    /// <param name="reason">The closing Order event's type (<c>OrderCancelled</c> or <c>OrderExpired</c>).</param>
    public ClosureEffect ApplyClosure(string reason, string? correlationId, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (FulfillmentTransitionTable.TryGetTarget(Status, FulfillmentAction.Close, out _))
        {
            Record(FulfillmentAction.Close, FulfillmentStatus.Cancelled, Actor.System, correlationId, now, reason);
            _domainEvents.Add(new FulfillmentCancelled(Id, TenantId, OrderId, OrderNumber, reason, Version, now));
            return ClosureEffect.Cancelled;
        }

        if (Status is FulfillmentStatus.Shipped or FulfillmentStatus.Delivered && !InterventionRequired)
        {
            InterventionRequired = true;
            InterventionReason = reason.Length <= FulfillmentTransition.MaxDetailLength ? reason : reason[..FulfillmentTransition.MaxDetailLength];
            Record(FulfillmentAction.FlagIntervention, Status, Actor.System, correlationId, now, reason);
            return ClosureEffect.InterventionFlagged;
        }

        return ClosureEffect.NoOp;
    }

    private TransitionCheck Legal(FulfillmentAction action) =>
        FulfillmentTransitionTable.TryGetTarget(Status, action, out _) ? TransitionCheck.Allowed : TransitionCheck.InvalidTransition;

    private TransitionCheck Apply(
        TransitionCheck check,
        FulfillmentAction action,
        Actor actor,
        string? correlationId,
        DateTimeOffset now,
        string? detail,
        Action? effect)
    {
        if (check != TransitionCheck.Allowed)
        {
            return check;
        }

        FulfillmentTransitionTable.TryGetTarget(Status, action, out var target);
        effect?.Invoke();
        Record(action, target, actor, correlationId, now, detail);
        return check;
    }

    private void Record(FulfillmentAction action, FulfillmentStatus to, Actor actor, string? correlationId, DateTimeOffset now, string? detail)
    {
        var from = Status;
        Status = to;
        Version++;
        UpdatedAt = now;
        _transitions.Add(new FulfillmentTransition(action, from, to, actor, correlationId, now, detail));
    }
}

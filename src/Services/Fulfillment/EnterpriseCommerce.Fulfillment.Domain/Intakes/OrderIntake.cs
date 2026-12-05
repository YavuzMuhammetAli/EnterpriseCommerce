namespace EnterpriseCommerce.Fulfillment.Domain.Intakes;

/// <summary>The state of an order intake (ADR-038 section 3). The names are stored, so they are a contract.</summary>
public enum IntakeState
{
    /// <summary>The order was confirmed and its snapshot is still to be fetched: the durable to-do item.</summary>
    AwaitingSnapshot,

    /// <summary>The fulfillment was created.</summary>
    Fulfilled,

    /// <summary>Order closed the order before a fulfillment existed: the closure tombstone (ADR-038 section 6).</summary>
    Closed,

    /// <summary>Order's answer broke the contract. Only an operator requeues it.</summary>
    Rejected,
}

/// <summary>
/// The intake of one order (ADR-038): Fulfillment's durable to-do item for a confirmed order and, for an order that
/// closed first, its tombstone. The primary key is the order ID. Nothing leaves <see cref="IntakeState.Fulfilled"/> or
/// <see cref="IntakeState.Closed"/>; <see cref="IntakeState.Rejected"/> leaves only through <see cref="Requeue"/>.
/// </summary>
public sealed class OrderIntake
{
    public const int MaxErrorLength = 64;

    private OrderIntake(Guid orderId, Guid tenantId, string orderNumber, IntakeState state, Guid? confirmedEventId, string? correlationId, DateTimeOffset now)
    {
        if (orderId == Guid.Empty || tenantId == Guid.Empty)
        {
            throw new ArgumentException("An intake needs its order and tenant.");
        }

        OrderId = orderId;
        TenantId = tenantId;
        OrderNumber = orderNumber;
        State = state;
        ConfirmedEventId = confirmedEventId;
        CorrelationId = correlationId;
        NextAttemptAt = now;
        CreatedAt = now;
        UpdatedAt = now;
    }

    /// <summary>For the persistence layer only.</summary>
    private OrderIntake()
    {
        OrderNumber = string.Empty;
    }

    public Guid OrderId { get; private set; }

    public Guid TenantId { get; private set; }

    public string OrderNumber { get; private set; }

    public IntakeState State { get; private set; }

    /// <summary>The <c>OrderConfirmed</c> event that caused the intake: the causation of <c>FulfillmentCreated</c>. Null for a tombstone.</summary>
    public Guid? ConfirmedEventId { get; private set; }

    public string? CorrelationId { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    public DateTimeOffset? LeaseUntil { get; private set; }

    /// <summary>A bounded code of the last failure, never customer data.</summary>
    public string? LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>The intake of a confirmed order, due now.</summary>
    public static OrderIntake Await(Guid orderId, Guid tenantId, string orderNumber, Guid confirmedEventId, string? correlationId, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderNumber);
        if (confirmedEventId == Guid.Empty)
        {
            throw new ArgumentException("An intake needs the confirming event.", nameof(confirmedEventId));
        }

        return new OrderIntake(orderId, tenantId, orderNumber, IntakeState.AwaitingSnapshot, confirmedEventId, correlationId, now);
    }

    /// <summary>The tombstone of an order that closed before it was confirmed here: a later confirmation is a no-op.</summary>
    public static OrderIntake Tombstone(Guid orderId, Guid tenantId, DateTimeOffset now) =>
        new(orderId, tenantId, string.Empty, IntakeState.Closed, null, null, now);

    /// <summary>Whether the intake belongs to the tenant. A mismatch is never acted on (ADR-014).</summary>
    public bool BelongsTo(Guid tenantId) => TenantId == tenantId;

    /// <summary>A closure before the fulfillment exists: an awaiting or rejected intake becomes closed, so a closed order is never fetched again (a worker holding a lease discards its snapshot at its final re-lock). Returns whether it changed.</summary>
    public bool Close(DateTimeOffset now)
    {
        if (State is not (IntakeState.AwaitingSnapshot or IntakeState.Rejected))
        {
            return false;
        }

        State = IntakeState.Closed;
        LeaseUntil = null;
        UpdatedAt = now;
        return true;
    }

    /// <summary>The fulfillment was created in the same transaction. Only an awaiting intake can be fulfilled.</summary>
    public void MarkFulfilled(DateTimeOffset now)
    {
        RequireAwaiting();
        State = IntakeState.Fulfilled;
        LeaseUntil = null;
        LastError = null;
        UpdatedAt = now;
    }

    /// <summary>Order's answer broke the contract: the intake stops until an operator requeues it.</summary>
    public void Reject(string errorCode, DateTimeOffset now)
    {
        RequireAwaiting();
        State = IntakeState.Rejected;
        LeaseUntil = null;
        LastError = Bound(errorCode);
        UpdatedAt = now;
    }

    /// <summary>No usable answer: the attempt is counted, the lease released and the next attempt scheduled.</summary>
    public void RecordUnavailable(string errorCode, DateTimeOffset nextAttemptAt, DateTimeOffset now)
    {
        RequireAwaiting();
        Attempts++;
        NextAttemptAt = nextAttemptAt;
        LeaseUntil = null;
        LastError = Bound(errorCode);
        UpdatedAt = now;
    }

    /// <summary>The operator's requeue of a rejected intake (ADR-038 section 7). Returns whether it changed.</summary>
    public bool Requeue(DateTimeOffset now)
    {
        if (State != IntakeState.Rejected)
        {
            return false;
        }

        State = IntakeState.AwaitingSnapshot;
        NextAttemptAt = now;
        UpdatedAt = now;
        return true;
    }

    private void RequireAwaiting()
    {
        if (State != IntakeState.AwaitingSnapshot)
        {
            throw new InvalidOperationException($"The intake is {State}, not awaiting its snapshot.");
        }
    }

    private static string Bound(string code) =>
        string.IsNullOrWhiteSpace(code) ? "unknown" : code.Length <= MaxErrorLength ? code : code[..MaxErrorLength];
}

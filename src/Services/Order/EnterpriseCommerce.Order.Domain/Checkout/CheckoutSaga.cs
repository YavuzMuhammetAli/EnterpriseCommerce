using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.Domain.Checkout;

/// <summary>The internal state of a checkout saga (ADR-031 section 6). Never exposed to a customer.</summary>
public enum CheckoutSagaState
{
    /// <summary>Creating the order's reservation with the identical, persisted request.</summary>
    ReservingStock,

    /// <summary>The checkout gave up waiting for Inventory: learning whether a reservation exists, to release it.</summary>
    ResolvingUnconfirmedReservation,

    /// <summary>Stock is reserved; a timer at the payment deadline. No remote step is due before it.</summary>
    AwaitingPayment,

    /// <summary>Compensation: releasing the reservation of a cancelled or expired order.</summary>
    ReleasingReservation,

    /// <summary>Final: nothing is pending for the order.</summary>
    Completed,

    /// <summary>Automatic work stopped after the attempt bound or a defect; an operator requeues it.</summary>
    Stuck,
}

/// <summary>The best-effort cart completion of the saga (ADR-032 section 3).</summary>
public enum CartCompletionState
{
    Pending,

    Done,

    Abandoned,
}

/// <summary>The result of one saga step, for the attempt record, the logs and the metrics (a bounded set).</summary>
public enum StepResult
{
    /// <summary>The step's state transition was applied.</summary>
    Advanced,

    /// <summary>No definitive answer: retried after the backoff.</summary>
    Retrying,

    /// <summary>The saga stopped for an operator.</summary>
    Stuck,

    /// <summary>The step was not due, or the state had moved on: nothing changed.</summary>
    Skipped,
}

/// <summary>One recorded attempt of a saga step or compensation (append-only, bounded by the attempt limits).</summary>
public sealed class CheckoutSagaAttempt
{
    private CheckoutSagaAttempt(Guid orderId, string step, StepResult result, string? failureCategory, DateTimeOffset at)
    {
        OrderId = orderId;
        Step = step;
        Result = result;
        FailureCategory = failureCategory;
        At = at;
    }

    /// <summary>For the persistence layer only.</summary>
    private CheckoutSagaAttempt()
    {
        Step = string.Empty;
    }

    public long Id { get; private set; }

    public Guid OrderId { get; private set; }

    /// <summary>The step: the state it ran in, or <c>CartCompletion</c>, <c>Cancellation</c>, <c>ReservationExpired</c>.</summary>
    public string Step { get; private set; }

    public StepResult Result { get; private set; }

    public string? FailureCategory { get; private set; }

    public DateTimeOffset At { get; private set; }

    internal static CheckoutSagaAttempt Record(Guid orderId, string step, StepResult result, string? failureCategory, DateTimeOffset at) =>
        new(orderId, step, result, failureCategory, at);
}

/// <summary>
/// The durable checkout saga of one order (ADR-031 sections 6 and 7): the state, the attempts, the due times, the lease,
/// and the decision of every step outcome. The saga only coordinates; the order owns its status rules, and Inventory and
/// Cart own their own.
/// </summary>
/// <remarks>
/// <para>
/// Every decision is a method here, applied in one short transaction after the remote call returned: the saga and its
/// order change together or not at all. A remote call is always idempotent, so a decision that is lost (a crash, a lost
/// lease) only repeats a safe call.
/// </para>
/// <para>
/// <see cref="DueAt"/> is the earlier of the main step's due time and the cart completion's: the worker claims by it.
/// </para>
/// </remarks>
public sealed class CheckoutSaga
{
    private readonly List<CheckoutSagaAttempt> _newAttempts = [];

    private CheckoutSaga(Guid orderId, DateTimeOffset now, string leaseOwner, DateTimeOffset leaseExpiresAt)
    {
        OrderId = orderId;
        State = CheckoutSagaState.ReservingStock;
        StepStartedAt = now;
        NextAttemptAt = now;
        CartCompletion = CartCompletionState.Pending;
        CartCompletionDueAt = now;
        LeaseOwner = leaseOwner;
        LeaseExpiresAt = leaseExpiresAt;
        CreatedAt = now;
        UpdatedAt = now;
        RecomputeDueAt();
    }

    /// <summary>For the persistence layer only.</summary>
    private CheckoutSaga()
    {
    }

    public Guid OrderId { get; private set; }

    public CheckoutSagaState State { get; private set; }

    /// <summary>The state a stuck saga stopped in, so that a requeue resumes it.</summary>
    public CheckoutSagaState? StuckInState { get; private set; }

    /// <summary>Failed attempts of the current state; reset when the state changes.</summary>
    public int Attempts { get; private set; }

    /// <summary>When the current state began: the reservation timeout runs from here.</summary>
    public DateTimeOffset StepStartedAt { get; private set; }

    /// <summary>When the main step is due; <c>null</c> when none is (completed or stuck).</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    public DateTimeOffset? LastAttemptAt { get; private set; }

    public string? LastFailureCategory { get; private set; }

    public CartCompletionState CartCompletion { get; private set; }

    public int CartCompletionAttempts { get; private set; }

    public DateTimeOffset? CartCompletionDueAt { get; private set; }

    /// <summary>The earlier of <see cref="NextAttemptAt"/> and <see cref="CartCompletionDueAt"/>: when the worker may claim it.</summary>
    public DateTimeOffset? DueAt { get; private set; }

    /// <summary>The worker or request that holds the saga; set by the claim, cleared by the result.</summary>
    public string? LeaseOwner { get; private set; }

    public DateTimeOffset? LeaseExpiresAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>The attempts recorded since the saga was loaded, to be appended by the save.</summary>
    public IReadOnlyList<CheckoutSagaAttempt> NewAttempts => _newAttempts;

    public bool IsFinished => State is CheckoutSagaState.Completed;

    /// <summary>Starts the saga of a new order, leased to the checkout request that runs its first step inline.</summary>
    public static CheckoutSaga Start(Guid orderId, DateTimeOffset now, string leaseOwner, DateTimeOffset leaseExpiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        return new CheckoutSaga(orderId, now, leaseOwner, leaseExpiresAt);
    }

    public bool IsLeasedBy(string owner) => string.Equals(LeaseOwner, owner, StringComparison.Ordinal);

    public bool IsMainStepDue(DateTimeOffset now) => NextAttemptAt is { } due && due <= now;

    public bool IsCartCompletionDue(DateTimeOffset now) =>
        CartCompletion == CartCompletionState.Pending && CartCompletionDueAt is { } due && due <= now;

    /// <summary>Gives the lease up: the result of the holder's work is saved, or it ran nothing.</summary>
    public void ReleaseLease()
    {
        LeaseOwner = null;
        LeaseExpiresAt = null;
    }

    public void ClearNewAttempts() => _newAttempts.Clear();

    /// <summary>
    /// The answer to the create-reservation request of <see cref="CheckoutSagaState.ReservingStock"/>. <paramref name="order"/>
    /// is the saga's order, locked in the same transaction.
    /// </summary>
    public StepResult ApplyReservationOutcome(CustomerOrder order, ReservationOutcome outcome, DateTimeOffset now, CheckoutPolicy policy, double jitter)
    {
        Guard(order);
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(policy);
        if (State != CheckoutSagaState.ReservingStock)
        {
            return StepResult.Skipped;
        }

        const string step = nameof(CheckoutSagaState.ReservingStock);
        switch (outcome)
        {
            case ReservationOutcome.Obtained { Reservation: var reservation }:
                if (!order.RecordReservation(reservation, now))
                {
                    return BecomeStuck(step, "reservation-mismatch", now);
                }

                switch (reservation.Status)
                {
                    case ReservationState.Active:
                        order.MarkAwaitingPayment(now);
                        MoveTo(CheckoutSagaState.AwaitingPayment, now, reservation.ExpiresAt + policy.ExpiryGrace);
                        return Recorded(step, StepResult.Advanced, null, now);
                    case ReservationState.Expired:
                        // A replay after a long outage: the reservation existed and ended. No stock is held.
                        order.FailCheckout(CheckoutFailureReason.ReservationExpired, now);
                        Complete(now);
                        return Recorded(step, StepResult.Advanced, null, now);
                    default:
                        // Released or committed: only Order releases or commits, and it has not. A contract violation.
                        return BecomeStuck(step, $"reservation-{reservation.Status.ToString().ToLowerInvariant()}", now);
                }

            case ReservationOutcome.Refused { Reason: var reason }:
                order.FailCheckout(reason, now);
                Complete(now);
                return Recorded(step, StepResult.Advanced, null, now);

            case ReservationOutcome.Failed { Failure: var failure }:
                if (failure.IsDefect)
                {
                    return BecomeStuck(step, failure.Category, now);
                }

                if (now - StepStartedAt >= policy.ReservationTimeout)
                {
                    // ADR-031 section 6: give up waiting, then learn whether an earlier attempt reserved anything.
                    order.FailCheckout(CheckoutFailureReason.InventoryUnavailable, now);
                    LastFailureCategory = failure.Category;
                    MoveTo(CheckoutSagaState.ResolvingUnconfirmedReservation, now, now + policy.Backoff(1, jitter));
                    return Recorded(step, StepResult.Advanced, failure.Category, now);
                }

                return Retry(step, failure, now, policy, jitter);

            default:
                throw new ArgumentOutOfRangeException(nameof(outcome));
        }
    }

    /// <summary>
    /// The resolution of <see cref="CheckoutSagaState.ResolvingUnconfirmedReservation"/>: the identical create request's
    /// answer, and, when it returned an active reservation, the release's answer.
    /// </summary>
    public StepResult ApplyResolution(CustomerOrder order, ReservationOutcome created, ReleaseOutcome? released, DateTimeOffset now, CheckoutPolicy policy, double jitter)
    {
        Guard(order);
        ArgumentNullException.ThrowIfNull(created);
        ArgumentNullException.ThrowIfNull(policy);
        if (State != CheckoutSagaState.ResolvingUnconfirmedReservation)
        {
            return StepResult.Skipped;
        }

        const string step = nameof(CheckoutSagaState.ResolvingUnconfirmedReservation);
        switch (created)
        {
            case ReservationOutcome.Refused:
                // The identical request was refused: no earlier attempt reserved anything.
                Complete(now);
                return Recorded(step, StepResult.Advanced, null, now);

            case ReservationOutcome.Obtained { Reservation: var reservation }:
                if (!order.RecordReservation(reservation, now))
                {
                    return BecomeStuck(step, "reservation-mismatch", now);
                }

                if (reservation.Status != ReservationState.Active)
                {
                    Complete(now);
                    return Recorded(step, StepResult.Advanced, null, now);
                }

                // An active reservation of a failed checkout: release it, now or in the compensation state.
                MoveTo(CheckoutSagaState.ReleasingReservation, now, now);
                return released is null ? Recorded(step, StepResult.Advanced, null, now) : ApplyReleaseOutcome(order, released, now, policy, jitter);

            case ReservationOutcome.Failed { Failure: var failure }:
                return failure.IsDefect ? BecomeStuck(step, failure.Category, now) : Retry(step, failure, now, policy, jitter);

            default:
                throw new ArgumentOutOfRangeException(nameof(created));
        }
    }

    /// <summary>
    /// The payment deadline of <see cref="CheckoutSagaState.AwaitingPayment"/>: Order's own clock closes the window at
    /// once, so no payment is collected afterwards, and the release follows as compensation.
    /// </summary>
    public StepResult ClosePaymentWindow(CustomerOrder order, DateTimeOffset now)
    {
        Guard(order);
        if (State != CheckoutSagaState.AwaitingPayment || !IsMainStepDue(now))
        {
            return StepResult.Skipped;
        }

        order.Expire(OrderClosedReason.PaymentWindowElapsed, now);
        MoveTo(CheckoutSagaState.ReleasingReservation, now, now);
        return Recorded(nameof(CheckoutSagaState.AwaitingPayment), StepResult.Advanced, null, now);
    }

    /// <summary>The answer to the release request of <see cref="CheckoutSagaState.ReleasingReservation"/>.</summary>
    public StepResult ApplyReleaseOutcome(CustomerOrder order, ReleaseOutcome outcome, DateTimeOffset now, CheckoutPolicy policy, double jitter)
    {
        Guard(order);
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(policy);
        if (State != CheckoutSagaState.ReleasingReservation)
        {
            return StepResult.Skipped;
        }

        const string step = nameof(CheckoutSagaState.ReleasingReservation);
        switch (outcome)
        {
            case ReleaseOutcome.Ended { Status: ReservationState.Released or ReservationState.Expired } ended:
                order.RecordReservationStatus(ended.Status, ended.Version, now);
                Complete(now);
                return Recorded(step, StepResult.Advanced, null, now);

            case ReleaseOutcome.Ended ended:
                return BecomeStuck(step, $"reservation-{ended.Status.ToString().ToLowerInvariant()}", now);

            case ReleaseOutcome.Failed { Failure: var failure }:
                return failure.IsDefect ? BecomeStuck(step, failure.Category, now) : Retry(step, failure, now, policy, jitter);

            default:
                throw new ArgumentOutOfRangeException(nameof(outcome));
        }
    }

    /// <summary>The answer to the best-effort cart completion (ADR-032 section 3).</summary>
    public StepResult ApplyCartCompletion(CartCompletionOutcome outcome, DateTimeOffset now, CheckoutPolicy policy, double jitter)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (CartCompletion != CartCompletionState.Pending)
        {
            return StepResult.Skipped;
        }

        const string step = "CartCompletion";
        if (outcome == CartCompletionOutcome.Answered)
        {
            CartCompletion = CartCompletionState.Done;
            CartCompletionDueAt = null;
            Touch(now);
            return Recorded(step, StepResult.Advanced, null, now);
        }

        CartCompletionAttempts++;
        if (CartCompletionAttempts >= policy.CartCompletionMaxAttempts)
        {
            CartCompletion = CartCompletionState.Abandoned;
            CartCompletionDueAt = null;
            Touch(now);
            return Recorded(step, StepResult.Stuck, "cart-completion-abandoned", now);
        }

        CartCompletionDueAt = now + policy.Backoff(CartCompletionAttempts, jitter);
        Touch(now);
        return Recorded(step, StepResult.Retrying, "cart-unavailable", now);
    }

    /// <summary>
    /// The customer's cancellation (ADR-031 section 8): the order is cancelled at once, and the saga releases the
    /// reservation as compensation.
    /// </summary>
    public CancelOutcome Cancel(CustomerOrder order, DateTimeOffset now)
    {
        Guard(order);
        var outcome = order.Cancel(now);
        if (outcome == CancelOutcome.Cancelled)
        {
            // An order awaits payment only while the saga waits for its deadline.
            MoveTo(CheckoutSagaState.ReleasingReservation, now, now);
            Recorded("Cancellation", StepResult.Advanced, null, now);
        }

        return outcome;
    }

    /// <summary>
    /// Inventory's <c>ReservationExpired</c> for the order's reservation (ADR-033 section 6). <c>false</c> when it changes
    /// nothing: the order and saga have moved on, so a late or duplicate event is a no-op.
    /// </summary>
    public bool ApplyReservationExpired(CustomerOrder order, ReservationRecord expired, DateTimeOffset now)
    {
        Guard(order);
        ArgumentNullException.ThrowIfNull(expired);
        if (order.Reservation.ReservationId is { } known && known != expired.ReservationId)
        {
            return false;
        }

        const string step = "ReservationExpired";
        switch (State)
        {
            case CheckoutSagaState.AwaitingPayment:
                order.RecordReservationStatus(ReservationState.Expired, expired.Version, now);
                order.Expire(OrderClosedReason.ReservationExpired, now);
                Complete(now);
                Recorded(step, StepResult.Advanced, null, now);
                return true;

            case CheckoutSagaState.ReservingStock or CheckoutSagaState.ResolvingUnconfirmedReservation:
                // The reservation was created and expired before Order recorded it.
                if (!order.RecordReservation(expired, now))
                {
                    return false;
                }

                order.FailCheckout(CheckoutFailureReason.ReservationExpired, now);
                Complete(now);
                Recorded(step, StepResult.Advanced, null, now);
                return true;

            case CheckoutSagaState.ReleasingReservation:
                // The compensation's reservation ended on its own: nothing is left to release.
                order.RecordReservationStatus(ReservationState.Expired, expired.Version, now);
                Complete(now);
                Recorded(step, StepResult.Advanced, null, now);
                return true;

            default:
                return false;
        }
    }

    /// <summary>An operator's requeue of a stuck saga, after fixing the cause (ORDER_OPERATIONS.md section 5).</summary>
    public bool Requeue(DateTimeOffset now)
    {
        if (State != CheckoutSagaState.Stuck || StuckInState is not { } resumed)
        {
            return false;
        }

        StuckInState = null;
        MoveTo(resumed, now, now);
        return true;
    }

    private StepResult Retry(string step, StepFailure failure, DateTimeOffset now, CheckoutPolicy policy, double jitter)
    {
        Attempts++;
        LastAttemptAt = now;
        LastFailureCategory = failure.Category;
        if (Attempts >= policy.MaxAttempts)
        {
            return BecomeStuck(step, failure.Category, now);
        }

        NextAttemptAt = now + policy.Backoff(Attempts, jitter);
        Touch(now);
        return Recorded(step, StepResult.Retrying, failure.Category, now);
    }

    private StepResult BecomeStuck(string step, string category, DateTimeOffset now)
    {
        StuckInState = State;
        State = CheckoutSagaState.Stuck;
        LastFailureCategory = category;
        LastAttemptAt = now;
        NextAttemptAt = null;
        Touch(now);
        return Recorded(step, StepResult.Stuck, category, now);
    }

    private void MoveTo(CheckoutSagaState state, DateTimeOffset now, DateTimeOffset nextAttemptAt)
    {
        State = state;
        Attempts = 0;
        StepStartedAt = now;
        LastAttemptAt = now;
        NextAttemptAt = nextAttemptAt;
        Touch(now);
    }

    private void Complete(DateTimeOffset now)
    {
        State = CheckoutSagaState.Completed;
        CompletedAt = now;
        LastAttemptAt = now;
        NextAttemptAt = null;
        Touch(now);
    }

    private StepResult Recorded(string step, StepResult result, string? failureCategory, DateTimeOffset now)
    {
        _newAttempts.Add(CheckoutSagaAttempt.Record(OrderId, step, result, failureCategory, now));
        return result;
    }

    private void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        RecomputeDueAt();
    }

    private void RecomputeDueAt()
    {
        var cartDue = CartCompletion == CartCompletionState.Pending ? CartCompletionDueAt : null;
        DueAt = (NextAttemptAt, cartDue) switch
        {
            ({ } main, { } cart) => main < cart ? main : cart,
            ({ } main, null) => main,
            (null, { } cart) => cart,
            _ => null,
        };
    }

    private void Guard(CustomerOrder order)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.Id != OrderId)
        {
            throw new ArgumentException("The saga coordinates its own order only.", nameof(order));
        }
    }
}

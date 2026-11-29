using EnterpriseCommerce.Payment.Domain.Common;

namespace EnterpriseCommerce.Payment.Domain.Payments;

/// <summary>What Order asks Payment to collect, validated by the application (ADR-034 sections 2 and 6).</summary>
public sealed record CreatePayment(
    Guid PaymentId,
    Guid OrderId,
    Guid TenantId,
    string OrderNumber,
    string CustomerSubject,
    decimal Amount,
    string Currency,
    DateTimeOffset PayBy,
    string PaymentMethod,
    string ClientId,
    string IdempotencyKey,
    byte[] RequestFingerprint,
    string CorrelationId);

/// <summary>What the next step of a payment is: a provider call, a local decision, or nothing.</summary>
public enum PaymentAction
{
    None,
    SendCharge,
    QueryCharge,
    SendRefund,
    QueryRefund,

    /// <summary>A decision on Payment's own clock or facts: a deadline, a closure, a lost answer, a new refund attempt.</summary>
    Decide,
}

/// <summary>The result of one step, for the logs and metrics (a bounded set).</summary>
public enum StepResult
{
    /// <summary>The payment changed status or its operation advanced.</summary>
    Advanced,

    /// <summary>No definitive answer: the step is repeated after the backoff.</summary>
    Waiting,

    /// <summary>Automatic work stopped for an operator.</summary>
    Intervention,

    /// <summary>The step was not due, or the payment had moved on: nothing changed.</summary>
    Skipped,
}

/// <summary>
/// One order's payment (ADR-034): the charge, its refunds, the status machine of section 5 and the facts learned of the
/// order. Every status change goes through the legal-transition table, increments <see cref="Version"/>, and appends a
/// history record; terminal statuses never reopen.
/// </summary>
/// <remarks>
/// <para>
/// A provider call never happens inside a decision. The application plans a step under the payment's lock, records a
/// send (<see cref="MarkSending"/>) in its own transaction, calls the provider outside any transaction, then applies the
/// answer in another short transaction. Every decision is therefore made on database time with the payment locked, and a
/// decision lost to a crash only repeats an idempotent provider call.
/// </para>
/// <para>
/// The rules that protect money: nothing is sent at or after <see cref="PayBy"/> or after the order closed; a charge is
/// never failed without a definitive answer (a decline, or "not found" once past the deadline and the settle time); a
/// success whose order closed is refunded; a refund is never recorded without the provider's success.
/// </para>
/// </remarks>
public sealed class OrderPayment : IHasDomainEvents
{
    private readonly List<ProviderOperation> _operations = [];
    private readonly List<PaymentTransitionRecord> _history = [];
    private readonly List<PaymentTransitionRecord> _newTransitions = [];
    private readonly List<IDomainEvent> _domainEvents = [];

    private OrderPayment(CreatePayment command, DateTimeOffset now, string leaseOwner, DateTimeOffset leaseExpiresAt)
    {
        Id = command.PaymentId;
        OrderId = command.OrderId;
        TenantId = command.TenantId;
        OrderNumber = command.OrderNumber;
        CustomerSubject = command.CustomerSubject;
        Amount = command.Amount;
        Currency = command.Currency;
        PayBy = command.PayBy;
        PaymentMethod = command.PaymentMethod;
        ClientId = command.ClientId;
        IdempotencyKey = command.IdempotencyKey;
        RequestFingerprint = [.. command.RequestFingerprint];
        CorrelationId = command.CorrelationId;
        Status = PaymentStatus.Initiated;
        OrderOutcome = OrderOutcome.Pending;
        CreatedAt = now;
        UpdatedAt = now;
        StepStartedAt = now;
        NextAttemptAt = now;
        LeaseOwner = leaseOwner;
        LeaseExpiresAt = leaseExpiresAt;
        Version = 1;
        _operations.Add(ProviderOperation.Charge(Id, Amount, Currency, now));
        AddRecord(PaymentTransitionRecord.Record(Id, Version, null, PaymentStatus.Initiated, null, now));
    }

    /// <summary>For the persistence layer only.</summary>
    private OrderPayment()
    {
        OrderNumber = string.Empty;
        CustomerSubject = string.Empty;
        Currency = string.Empty;
        PaymentMethod = string.Empty;
        ClientId = string.Empty;
        IdempotencyKey = string.Empty;
        RequestFingerprint = [];
        CorrelationId = string.Empty;
    }

    public Guid Id { get; private set; }

    public Guid OrderId { get; private set; }

    /// <summary>The selling merchant, as Order stated it: the events' key and tenant.</summary>
    public Guid TenantId { get; private set; }

    public string OrderNumber { get; private set; }

    /// <summary>The payer, as Order stated it: the only subject that may read the payment.</summary>
    public string CustomerSubject { get; private set; }

    public decimal Amount { get; private set; }

    public string Currency { get; private set; }

    /// <summary>No charge is sent at or after this time (Order's deadline minus its margin).</summary>
    public DateTimeOffset PayBy { get; private set; }

    /// <summary>The synthetic payment method token. Never card data, never published.</summary>
    public string PaymentMethod { get; private set; }

    /// <summary>The service client that created the payment: the idempotency scope, and the only internal reader.</summary>
    public string ClientId { get; private set; }

    public string IdempotencyKey { get; private set; }

    public byte[] RequestFingerprint { get; private set; }

    /// <summary>The creation's correlation ID, reused by the worker's later steps.</summary>
    public string CorrelationId { get; private set; }

    public PaymentStatus Status { get; private set; }

    public PaymentFailureReason? FailureReason { get; private set; }

    public InterventionReason? InterventionReason { get; private set; }

    /// <summary>The status an operator's requeue resumes, while the payment requires intervention.</summary>
    public PaymentStatus? ResumeStatus { get; private set; }

    public OrderOutcome OrderOutcome { get; private set; }

    public DateTimeOffset? OrderOutcomeAt { get; private set; }

    /// <summary>Failed attempts of the current status, for the backoff; reset when the status changes.</summary>
    public int Attempts { get; private set; }

    /// <summary>When the current status began: the reconciliation timeout and the refund round run from here.</summary>
    public DateTimeOffset StepStartedAt { get; private set; }

    /// <summary>When the next step is due; <c>null</c> when none is.</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    public string? LeaseOwner { get; private set; }

    public DateTimeOffset? LeaseExpiresAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>1 when created, then increased by exactly one per transition.</summary>
    public int Version { get; private set; }

    public IReadOnlyList<ProviderOperation> Operations => _operations;

    public IReadOnlyList<PaymentTransitionRecord> History => _history;

    /// <summary>The transitions recorded since the payment was loaded, to be stamped and appended by the save.</summary>
    public IReadOnlyList<PaymentTransitionRecord> NewTransitions => _newTransitions;

    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents;

    public ProviderOperation Charge => _operations.Single(operation => operation.Kind == OperationKind.Charge);

    /// <summary>The latest refund attempt, or <c>null</c> before any refund.</summary>
    public ProviderOperation? CurrentRefund => _operations.Where(operation => operation.Kind == OperationKind.Refund).MaxBy(operation => operation.Sequence);

    public bool IsTerminal => PaymentTransitions.IsTerminal(Status);

    public void ClearDomainEvents() => _domainEvents.Clear();

    public void ClearNewTransitions() => _newTransitions.Clear();

    /// <summary>Records a new payment as <see cref="PaymentStatus.Initiated"/>, leased to the request that sends its first charge inline.</summary>
    /// <exception cref="ArgumentException">An invariant is broken; the application validates every input before.</exception>
    public static OrderPayment Create(CreatePayment command, DateTimeOffset now, string leaseOwner, DateTimeOffset leaseExpiresAt)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseOwner);
        Require(command.PaymentId != Guid.Empty && command.OrderId != Guid.Empty && command.TenantId != Guid.Empty, "A payment needs its ID, order and tenant.");
        Require(PaymentReferences.IsValidOrderNumber(command.OrderNumber), "A payment needs the order number.");
        Require(PaymentReferences.IsValidSubject(command.CustomerSubject), "A payment needs a valid payer.");
        Require(PaymentMoney.IsValidAmount(command.Amount), "A payment amount is positive, bounded and exact to 2 decimals.");
        Require(PaymentMoney.IsSupportedCurrency(command.Currency), "A payment needs a supported currency.");
        Require(PaymentReferences.IsValidPaymentMethod(command.PaymentMethod), "A payment needs a synthetic payment method token.");
        Require(command.ClientId is { Length: > 0 and <= PaymentReferences.MaxClientIdLength }, "A payment needs its client.");
        Require(command.IdempotencyKey is { Length: > 0 and <= PaymentReferences.MaxIdempotencyKeyLength }, "A payment needs its idempotency key.");
        Require(command.RequestFingerprint is { Length: 32 }, "A payment needs its request fingerprint.");
        Require(command.CorrelationId is { Length: > 0 and <= PaymentReferences.MaxCorrelationIdLength }, "A payment needs its correlation ID.");
        Require(command.PayBy > now, "A payment's deadline must be in the future.");
        return new OrderPayment(command, now, leaseOwner, leaseExpiresAt);
    }

    public bool IsLeasedBy(string owner) => string.Equals(LeaseOwner, owner, StringComparison.Ordinal);

    public bool IsDue(DateTimeOffset now) => NextAttemptAt is { } due && due <= now;

    /// <summary>Gives the lease up: the holder's work is saved, or it ran nothing.</summary>
    public void ReleaseLease()
    {
        LeaseOwner = null;
        LeaseExpiresAt = null;
    }

    /// <summary>Takes a free or expired lease (the create request's inline step); <c>false</c> when another holder has it.</summary>
    public bool TryLease(string owner, DateTimeOffset now, DateTimeOffset expiresAt)
    {
        if (LeaseOwner is not null && LeaseExpiresAt > now && !IsLeasedBy(owner))
        {
            return false;
        }

        LeaseOwner = owner;
        LeaseExpiresAt = expiresAt;
        return true;
    }

    /// <summary>The next step and its operation. Read under the payment's lock; it changes nothing.</summary>
    public (PaymentAction Action, ProviderOperation? Operation) Plan(DateTimeOffset now)
    {
        var charge = Charge;
        switch (Status)
        {
            case PaymentStatus.Initiated:
                // Never sent: send while allowed, otherwise decide (the window or the order closed). Sent before (a crash
                // or a lost lease): decide, which reconciles; never resend blindly.
                return MaySend(charge, now) && charge.SendCount == 0 ? (PaymentAction.SendCharge, charge) : (PaymentAction.Decide, charge);
            case PaymentStatus.Processing:
                return (PaymentAction.QueryCharge, charge);
            case PaymentStatus.Unresolved:
                // Not found before: send again while allowed; otherwise query again, which fails it once settled.
                return MaySend(charge, now) ? (PaymentAction.SendCharge, charge) : (PaymentAction.QueryCharge, charge);
            case PaymentStatus.RefundPending:
                return CurrentRefund switch
                {
                    { Status: OperationStatus.Created } refund => (PaymentAction.SendRefund, refund),
                    { Status: OperationStatus.InFlight or OperationStatus.Pending } refund => (PaymentAction.QueryRefund, refund),
                    var refund => (PaymentAction.Decide, refund),
                };
            default:
                return (PaymentAction.None, null);
        }
    }

    /// <summary>Whether <paramref name="operation"/> may be sent now: the charge before the deadline of an open order, a refund while one is due.</summary>
    public bool MaySend(ProviderOperation operation, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return operation.Status == OperationStatus.Created && operation.Kind switch
        {
            OperationKind.Charge => Status is PaymentStatus.Initiated or PaymentStatus.Unresolved && now < PayBy && OrderOutcome != OrderOutcome.Closed,
            _ => Status == PaymentStatus.RefundPending && ReferenceEquals(operation, CurrentRefund),
        };
    }

    /// <summary>
    /// Records that <paramref name="operation"/> is being sent, in its own transaction before the call; <c>false</c> when
    /// it may not be sent now, and nothing changes.
    /// </summary>
    public bool MarkSending(ProviderOperation operation, DateTimeOffset now)
    {
        if (!_operations.Contains(operation) || !MaySend(operation, now))
        {
            return false;
        }

        operation.MarkSending(now);
        UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// The local decisions of <see cref="PaymentAction.Decide"/>: a never-sent charge past its deadline or of a closed
    /// order fails; a charge whose answer was lost becomes unresolved; a refund round that needs a new attempt gets one.
    /// </summary>
    public StepResult Decide(DateTimeOffset now, PaymentPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var charge = Charge;
        switch (Status)
        {
            case PaymentStatus.Initiated when charge.SendCount == 0:
                if (OrderOutcome == OrderOutcome.Closed)
                {
                    charge.Abandon(now);
                    Fail(PaymentFailureReason.OrderClosed, now);
                    return StepResult.Advanced;
                }

                if (now >= PayBy)
                {
                    charge.Abandon(now);
                    Fail(PaymentFailureReason.PaymentWindowElapsed, now);
                    return StepResult.Advanced;
                }

                return StepResult.Skipped;

            case PaymentStatus.Initiated:
                // Sent, and no answer recorded: the provider may have charged. Reconcile; never resend blindly.
                Transition(PaymentStatus.Unresolved, "AnswerLost", now);
                NextAttemptAt = now;
                return StepResult.Advanced;

            case PaymentStatus.RefundPending when CurrentRefund is null or { Status: OperationStatus.Failed or OperationStatus.Abandoned }:
                return StartRefundAttempt(now, policy);

            default:
                return StepResult.Skipped;
        }
    }

    /// <summary>The provider's answer about the charge: to a send, or to a query.</summary>
    public StepResult ApplyChargeAnswer(ProviderOperation operation, ProviderAnswer answer, bool wasQuery, DateTimeOffset now, PaymentPolicy policy, double jitter)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(policy);
        if (operation.Kind != OperationKind.Charge || !_operations.Contains(operation)
            || Status is not (PaymentStatus.Initiated or PaymentStatus.Unresolved or PaymentStatus.Processing)
            || !(operation.Status is OperationStatus.InFlight or OperationStatus.Pending
                || (wasQuery && operation.Status == OperationStatus.Created && operation.SendCount > 0)))
        {
            // The payment moved on (a lost lease, a duplicate answer): a repeated answer never changes it again.
            return StepResult.Skipped;
        }

        if (wasQuery)
        {
            operation.MarkQueried(now);
        }

        switch (answer)
        {
            case ProviderAnswer.Succeeded { Reference: var reference }:
                if (!IsValidReference(reference) || (operation.ProviderReference is { } known && known != reference))
                {
                    return Intervene(Payments.InterventionReason.ProviderContractViolation, now);
                }

                operation.Succeed(reference, now);
                Succeed(now);
                return StepResult.Advanced;

            case ProviderAnswer.Refused { Code: var code }:
                operation.Fail(Bounded(code), now);
                Fail(PaymentFailureReason.Declined, now);
                return StepResult.Advanced;

            case ProviderAnswer.Pending { Reference: var reference }:
                if (!IsValidReference(reference))
                {
                    return Intervene(Payments.InterventionReason.ProviderContractViolation, now);
                }

                operation.Accept(reference);
                if (Status != PaymentStatus.Processing)
                {
                    Transition(PaymentStatus.Processing, null, now);
                    NextAttemptAt = now + policy.Backoff(1, jitter);
                    return StepResult.Advanced;
                }

                return Wait(now, policy, jitter);

            case ProviderAnswer.NotFound:
                return ApplyChargeNotFound(operation, now, policy, jitter);

            case ProviderAnswer.Unknown or ProviderAnswer.Unavailable:
                if (Status == PaymentStatus.Initiated)
                {
                    // ADR-034 section 5: a timeout or a refusal to process is never a failure; reconcile by key.
                    Transition(PaymentStatus.Unresolved, answer is ProviderAnswer.Unknown ? "ProviderTimeout" : "ProviderUnavailable", now);
                    NextAttemptAt = now + policy.Backoff(1, jitter);
                    return StepResult.Advanced;
                }

                return Wait(now, policy, jitter);

            default:
                throw new ArgumentOutOfRangeException(nameof(answer));
        }
    }

    /// <summary>The provider's answer about the current refund attempt: to a send, or to a query.</summary>
    public StepResult ApplyRefundAnswer(ProviderOperation operation, ProviderAnswer answer, bool wasQuery, DateTimeOffset now, PaymentPolicy policy, double jitter)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(policy);
        if (operation.Kind != OperationKind.Refund || !ReferenceEquals(operation, CurrentRefund) || Status != PaymentStatus.RefundPending
            || operation.Status is not (OperationStatus.InFlight or OperationStatus.Pending))
        {
            return StepResult.Skipped;
        }

        if (wasQuery)
        {
            operation.MarkQueried(now);
        }

        switch (answer)
        {
            case ProviderAnswer.Succeeded { Reference: var reference }:
                if (!IsValidReference(reference))
                {
                    return Intervene(Payments.InterventionReason.ProviderContractViolation, now);
                }

                operation.Succeed(reference, now);
                Transition(PaymentStatus.Refunded, null, now);
                CompletedAt = now;
                NextAttemptAt = null;
                return StepResult.Advanced;

            case ProviderAnswer.Refused { Code: var code }:
                operation.Fail(Bounded(code), now);
                return StartRefundAttempt(now, policy, jitter);

            case ProviderAnswer.Pending { Reference: var reference }:
                if (!IsValidReference(reference))
                {
                    return Intervene(Payments.InterventionReason.ProviderContractViolation, now);
                }

                operation.Accept(reference);
                return Wait(now, policy, jitter);

            case ProviderAnswer.NotFound:
                // A refund has no deadline: the same key is sent again.
                operation.Resend();
                Attempts++;
                NextAttemptAt = now;
                UpdatedAt = now;
                return StepResult.Advanced;

            case ProviderAnswer.Unknown or ProviderAnswer.Unavailable:
                return Wait(now, policy, jitter);

            default:
                throw new ArgumentOutOfRangeException(nameof(answer));
        }
    }

    /// <summary>
    /// Order's <c>OrderCancelled</c> or <c>OrderExpired</c> (ADR-036 section 5); <c>false</c> when the order's outcome was
    /// already known, and nothing changes. A never-sent charge fails, a success is refunded, an in-flight charge is
    /// reconciled at once and refunded if it succeeded.
    /// </summary>
    public bool RecordOrderClosed(DateTimeOffset now, PaymentPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (OrderOutcome != OrderOutcome.Pending)
        {
            return false;
        }

        OrderOutcome = OrderOutcome.Closed;
        OrderOutcomeAt = now;
        UpdatedAt = now;
        switch (Status)
        {
            case PaymentStatus.Initiated when Charge.SendCount == 0:
                Charge.Abandon(now);
                Fail(PaymentFailureReason.OrderClosed, now);
                break;
            case PaymentStatus.Succeeded:
                EnterRefund(now);
                break;
            case PaymentStatus.Initiated or PaymentStatus.Processing or PaymentStatus.Unresolved:
                NextAttemptAt = now;
                break;
            case PaymentStatus.RequiresIntervention when ResumeStatus is PaymentStatus.Processing or PaymentStatus.Unresolved:
                // Recorded: a success after the operator's requeue becomes a refund at once.
                break;
        }

        return true;
    }

    /// <summary>Order's <c>OrderConfirmed</c> with this payment; <c>false</c> when it does not apply, and nothing changes.</summary>
    public bool RecordOrderConfirmed(DateTimeOffset now)
    {
        if (OrderOutcome != OrderOutcome.Pending || Status != PaymentStatus.Succeeded)
        {
            return false;
        }

        OrderOutcome = OrderOutcome.Confirmed;
        OrderOutcomeAt = now;
        CompletedAt = now;
        UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// An operator's requeue of a payment that requires intervention (PAYMENT_OPERATIONS.md section 5); <c>false</c>
    /// otherwise. It mirrors the runbook's SQL: resume the recorded status with a fresh attempt budget and timeout.
    /// </summary>
    public bool Requeue(DateTimeOffset now)
    {
        if (Status != PaymentStatus.RequiresIntervention || ResumeStatus is not { } resumed)
        {
            return false;
        }

        ResumeStatus = null;
        InterventionReason = null;
        Transition(resumed, "OperatorRequeue", now);
        NextAttemptAt = now;
        return true;
    }

    private StepResult ApplyChargeNotFound(ProviderOperation operation, DateTimeOffset now, PaymentPolicy policy, double jitter)
    {
        if (Status == PaymentStatus.Processing)
        {
            // The provider accepted the charge before, and now does not know it: a contract violation, never "not charged".
            return Intervene(Payments.InterventionReason.ProviderContractViolation, now);
        }

        if (now < PayBy && OrderOutcome != OrderOutcome.Closed)
        {
            // Never executed, and still allowed: send again under the same key.
            operation.Resend();
            Attempts++;
            NextAttemptAt = now;
            UpdatedAt = now;
            return StepResult.Advanced;
        }

        var settledAt = (operation.LastSentAt ?? operation.CreatedAt) + policy.SubmissionSettleTime;
        if (now < settledAt)
        {
            Attempts++;
            NextAttemptAt = settledAt;
            UpdatedAt = now;
            return StepResult.Waiting;
        }

        operation.Abandon(now);
        Fail(OrderOutcome == OrderOutcome.Closed ? PaymentFailureReason.OrderClosed : PaymentFailureReason.PaymentWindowElapsed, now);
        return StepResult.Advanced;
    }

    private StepResult StartRefundAttempt(DateTimeOffset now, PaymentPolicy policy, double jitter = 0.5)
    {
        // The round: the attempts since the status began, so an operator's requeue gives a fresh budget.
        var attempts = _operations.Count(operation => operation.Kind == OperationKind.Refund && operation.CreatedAt >= StepStartedAt);
        if (attempts >= policy.RefundMaxAttempts)
        {
            return Intervene(Payments.InterventionReason.RefundFailed, now);
        }

        var next = (CurrentRefund?.Sequence ?? 0) + 1;
        _operations.Add(ProviderOperation.Refund(Id, next, Amount, Currency, now));
        NextAttemptAt = attempts == 0 ? now : now + policy.Backoff(attempts, jitter);
        UpdatedAt = now;
        return StepResult.Advanced;
    }

    private void Succeed(DateTimeOffset now)
    {
        Transition(PaymentStatus.Succeeded, null, now);
        NextAttemptAt = null;
        _domainEvents.Add(new PaymentSucceeded(Id, TenantId, OrderId, OrderNumber, Amount, Currency, Version, now));
        if (OrderOutcome == OrderOutcome.Closed)
        {
            // The order closed before the success: the charge cannot be kept (ADR-035 section 6).
            EnterRefund(now);
        }
    }

    private void EnterRefund(DateTimeOffset now)
    {
        Transition(PaymentStatus.RefundPending, "OrderClosed", now);
        _operations.Add(ProviderOperation.Refund(Id, (CurrentRefund?.Sequence ?? 0) + 1, Amount, Currency, now));
        NextAttemptAt = now;
    }

    private void Fail(PaymentFailureReason reason, DateTimeOffset now)
    {
        FailureReason = reason;
        Transition(PaymentStatus.Failed, reason.ToString(), now);
        CompletedAt = now;
        NextAttemptAt = null;
        _domainEvents.Add(new PaymentFailed(Id, TenantId, OrderId, OrderNumber, reason, Version, now));
    }

    private StepResult Intervene(InterventionReason reason, DateTimeOffset now)
    {
        ResumeStatus = Status is PaymentStatus.Initiated ? PaymentStatus.Unresolved : Status;
        InterventionReason = reason;
        Transition(PaymentStatus.RequiresIntervention, reason.ToString(), now);
        NextAttemptAt = null;
        return StepResult.Intervention;
    }

    /// <summary>No definitive answer: wait for the backoff, or stop for an operator once the reconciliation timed out.</summary>
    private StepResult Wait(DateTimeOffset now, PaymentPolicy policy, double jitter)
    {
        if (now - StepStartedAt >= policy.ReconciliationTimeout)
        {
            return Intervene(Payments.InterventionReason.ReconciliationTimedOut, now);
        }

        Attempts++;
        NextAttemptAt = now + policy.Backoff(Attempts, jitter);
        UpdatedAt = now;
        return StepResult.Waiting;
    }

    private void Transition(PaymentStatus to, string? reason, DateTimeOffset now)
    {
        if (!PaymentTransitions.IsAllowed(Status, to))
        {
            throw new InvalidOperationException($"A payment cannot move from {Status} to {to}.");
        }

        var from = Status;
        Status = to;
        Version++;
        Attempts = 0;
        StepStartedAt = now;
        UpdatedAt = now;
        AddRecord(PaymentTransitionRecord.Record(Id, Version, from, to, reason, now));
    }

    private void AddRecord(PaymentTransitionRecord record)
    {
        _history.Add(record);
        _newTransitions.Add(record);
    }

    private static bool IsValidReference(string? reference) =>
        reference is { Length: > 0 and <= ProviderAnswer.MaxReferenceLength } && !reference.Any(char.IsControl);

    private static string Bounded(string? code) =>
        code is { Length: > 0 } ? (code.Length <= ProviderAnswer.MaxCodeLength ? code : code[..ProviderAnswer.MaxCodeLength]) : "unspecified";

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new ArgumentException(message);
        }
    }
}

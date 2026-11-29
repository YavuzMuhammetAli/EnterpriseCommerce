namespace EnterpriseCommerce.Payment.Domain.Payments;

/// <summary>
/// One financial operation at the provider: the payment's charge, or one refund attempt (ADR-034 sections 4 and 6). It
/// exists with its stable idempotency key and amount before its first send, and every retry sends the identical request
/// under that key, so a retry, a restart or a lost lease never creates a second operation.
/// </summary>
public sealed class ProviderOperation
{
    private ProviderOperation(Guid paymentId, OperationKind kind, int sequence, decimal amount, string currency, DateTimeOffset now)
    {
        Id = Guid.CreateVersion7(now);
        PaymentId = paymentId;
        Kind = kind;
        Sequence = sequence;
        IdempotencyKey = kind == OperationKind.Charge ? $"charge-{paymentId:D}" : $"refund-{paymentId:D}-{sequence}";
        Amount = amount;
        Currency = currency;
        Status = OperationStatus.Created;
        CreatedAt = now;
    }

    /// <summary>For the persistence layer only.</summary>
    private ProviderOperation()
    {
        IdempotencyKey = string.Empty;
        Currency = string.Empty;
    }

    public Guid Id { get; private set; }

    public Guid PaymentId { get; private set; }

    public OperationKind Kind { get; private set; }

    /// <summary>1 for the charge; the attempt number for a refund.</summary>
    public int Sequence { get; private set; }

    /// <summary><c>charge-{paymentId}</c>, or <c>refund-{paymentId}-{n}</c>: unique, and never reused for another operation.</summary>
    public string IdempotencyKey { get; private set; }

    public decimal Amount { get; private set; }

    public string Currency { get; private set; }

    public OperationStatus Status { get; private set; }

    /// <summary>The provider's synthetic reference, once it accepted the operation.</summary>
    public string? ProviderReference { get; private set; }

    /// <summary>The provider's bounded code of a refusal.</summary>
    public string? FailureCode { get; private set; }

    /// <summary>How often it was sent: 0 means it was never sent, whatever its status.</summary>
    public int SendCount { get; private set; }

    public int QueryCount { get; private set; }

    public DateTimeOffset? LastSentAt { get; private set; }

    public DateTimeOffset? LastQueriedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsOpen => Status is OperationStatus.Created or OperationStatus.InFlight or OperationStatus.Pending;

    internal static ProviderOperation Charge(Guid paymentId, decimal amount, string currency, DateTimeOffset now) =>
        new(paymentId, OperationKind.Charge, 1, amount, currency, now);

    internal static ProviderOperation Refund(Guid paymentId, int attempt, decimal amount, string currency, DateTimeOffset now) =>
        new(paymentId, OperationKind.Refund, attempt, amount, currency, now);

    /// <summary>Recorded before every send, in its own transaction: a crash after the call is never taken for "never sent".</summary>
    internal void MarkSending(DateTimeOffset now)
    {
        Status = OperationStatus.InFlight;
        SendCount++;
        LastSentAt = now;
    }

    internal void MarkQueried(DateTimeOffset now)
    {
        QueryCount++;
        LastQueriedAt = now;
    }

    internal void Succeed(string reference, DateTimeOffset now)
    {
        ProviderReference = reference;
        Status = OperationStatus.Succeeded;
        CompletedAt = now;
    }

    internal void Fail(string code, DateTimeOffset now)
    {
        FailureCode = code;
        Status = OperationStatus.Failed;
        CompletedAt = now;
    }

    internal void Accept(string reference)
    {
        ProviderReference = reference;
        Status = OperationStatus.Pending;
    }

    /// <summary>Not found at the provider: to be sent again under the same key.</summary>
    internal void Resend() => Status = OperationStatus.Created;

    internal void Abandon(DateTimeOffset now)
    {
        Status = OperationStatus.Abandoned;
        CompletedAt = now;
    }
}

/// <summary>One recorded transition of a payment: the append-only history (ADR-034 section 5).</summary>
public sealed class PaymentTransitionRecord
{
    public const int MaxReasonLength = 40;

    private PaymentTransitionRecord(Guid paymentId, int version, PaymentStatus? from, PaymentStatus to, string? reason, DateTimeOffset at)
    {
        PaymentId = paymentId;
        Version = version;
        FromStatus = from;
        ToStatus = to;
        Reason = reason;
        At = at;
        CorrelationId = string.Empty;
        CausationId = string.Empty;
    }

    /// <summary>For the persistence layer only.</summary>
    private PaymentTransitionRecord()
    {
        CorrelationId = string.Empty;
        CausationId = string.Empty;
    }

    public Guid PaymentId { get; private set; }

    /// <summary>The payment's version after the transition.</summary>
    public int Version { get; private set; }

    /// <summary><c>null</c> for the creation.</summary>
    public PaymentStatus? FromStatus { get; private set; }

    public PaymentStatus ToStatus { get; private set; }

    /// <summary>A bounded reason token, for example <c>Declined</c> or <c>OrderClosed</c>.</summary>
    public string? Reason { get; private set; }

    /// <summary>The flow's correlation ID, stamped by the save from the transaction's message metadata.</summary>
    public string CorrelationId { get; private set; }

    public string CausationId { get; private set; }

    public DateTimeOffset At { get; private set; }

    internal static PaymentTransitionRecord Record(Guid paymentId, int version, PaymentStatus? from, PaymentStatus to, string? reason, DateTimeOffset at) =>
        new(paymentId, version, from, to, reason, at);

    /// <summary>Sets the correlation and causation IDs once, before the record is first saved.</summary>
    public void Stamp(string correlationId, string causationId)
    {
        ArgumentException.ThrowIfNullOrEmpty(correlationId);
        ArgumentException.ThrowIfNullOrEmpty(causationId);
        if (CorrelationId.Length == 0)
        {
            CorrelationId = correlationId;
            CausationId = causationId;
        }
    }
}

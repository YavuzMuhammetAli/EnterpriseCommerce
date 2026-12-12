namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>Where a notification came from: the source event and the tracing IDs (ADR-040 section 2).</summary>
/// <param name="SourceEventId">The <c>eventId</c> of the fact, or <see langword="null" /> for a security email.</param>
/// <param name="CorrelationId">The flow's correlation ID.</param>
/// <param name="CausationId">The <c>eventId</c> of the causing message (for a fact, the fact itself).</param>
public sealed record NotificationOrigin(Guid? SourceEventId, string? CorrelationId, string? CausationId)
{
    public static NotificationOrigin None { get; } = new(null, null, null);
}

/// <summary>The stored state of a notification: what persistence hands to <see cref="Notification.Restore" />.</summary>
public sealed record NotificationSnapshot
{
    public required Guid Id { get; init; }

    public required string KindKey { get; init; }

    public required string IdempotencyKey { get; init; }

    public Guid? SourceEventId { get; init; }

    public string? CorrelationId { get; init; }

    public string? CausationId { get; init; }

    public Guid? TenantId { get; init; }

    public Guid? OrderId { get; init; }

    public string? RecipientSubject { get; init; }

    public required IReadOnlyDictionary<string, string> TemplateData { get; init; }

    public required int TemplateVersion { get; init; }

    public required string Culture { get; init; }

    public required NotificationStatus Status { get; init; }

    /// <summary>The send attempts made (the count, not the rows).</summary>
    public required int AttemptCount { get; init; }

    public required int SendBudgetStart { get; init; }

    public required int Deferrals { get; init; }

    public DateTimeOffset? NextAttemptAt { get; init; }

    public string? LeaseOwner { get; init; }

    public DateTimeOffset? LeaseUntil { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public string? LastErrorCode { get; init; }

    public string? ProviderMessageId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? SentAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>The stored attempts, in any order.</summary>
    public IReadOnlyList<DeliveryAttempt> DeliveryAttempts { get; init; } = [];
}

/// <summary>What a claim did.</summary>
public enum ClaimResult
{
    /// <summary>The caller holds the lease and must work on the notification.</summary>
    Claimed = 0,

    /// <summary>
    /// The lease was recovered from a crashed holder, its in-flight attempt was ambiguous, and the notification already moved on
    /// (a retry, or an operator's attention). There is nothing to process now.
    /// </summary>
    Resolved = 1,
}

/// <summary>What the operator requeue did.</summary>
public enum RequeueResult
{
    Requeued = 0,

    /// <summary>The notification was already pending.</summary>
    NoOp = 1,

    /// <summary>The maximum age has passed: it is not requeued (a security email's content is gone).</summary>
    Expired = 2,
}

/// <summary>
/// One email to one recipient (ADR-040 section 2). It never holds an address, a link, a rendered body, a token or a name:
/// the recipient is resolved at each attempt and a security email's content lives encrypted in its own store (ADR-042).
/// </summary>
/// <remarks>
/// Every status change goes through <see cref="NotificationTransitions" />. Every method that finishes or defers work takes
/// the lease owner and refuses another one, so a worker that lost its lease changes nothing.
/// </remarks>
public sealed class Notification
{
    public const int MaxSubjectLength = 128;

    public const int MaxCorrelationLength = 64;

    public const int MaxCodeLength = 64;

    public const int MaxCultureLength = 10;

    public const int MaxLeaseOwnerLength = 100;

    public const int MaxProviderMessageIdLength = 256;

    private readonly List<DeliveryAttempt> _attempts = [];

    private Notification(NotificationKind kind, TemplateData data)
    {
        Kind = kind;
        TemplateData = data;
    }

    public Guid Id { get; private set; }

    public NotificationKind Kind { get; }

    public NotificationCategory Category => Kind.Category;

    public NotificationChannel Channel => NotificationChannel.Email;

    public string IdempotencyKey { get; private set; } = string.Empty;

    public Guid? SourceEventId { get; private set; }

    public string? CorrelationId { get; private set; }

    public string? CausationId { get; private set; }

    public Guid? TenantId { get; private set; }

    /// <summary>
    /// The order the notification is about (an order notification only). ADR-040 section 2 does not list it, but the worker
    /// needs it to ask Order for the context, and it is part of every key.
    /// </summary>
    public Guid? OrderId { get; private set; }

    /// <summary>The subject: set at creation for a merchant child, learned from Order for a customer, never for a security email.</summary>
    public string? RecipientSubject { get; private set; }

    public RecipientRole RecipientRole => Kind.RecipientRole;

    /// <summary>The order number, shown in the history.</summary>
    public string? Reference => TemplateData.OrderNumber;

    public TemplateData TemplateData { get; }

    public int TemplateVersion { get; private set; }

    public string Culture { get; private set; } = string.Empty;

    public NotificationStatus Status { get; private set; }

    /// <summary>The send attempts made. A resolution deferral is not one.</summary>
    public int Attempts { get; private set; }

    /// <summary>
    /// The value of <see cref="Attempts" /> when the current send budget began: 0 at creation, and the attempts made so far at
    /// each operator requeue. Attempt numbers keep increasing; the send limit and the ambiguity rule count only what came after.
    /// </summary>
    public int SendBudgetStart { get; private set; }

    /// <summary>The send attempts of the current budget.</summary>
    public int BudgetAttempts => Attempts - SendBudgetStart;

    /// <summary>
    /// How often the notification was deferred (a transient send, a first ambiguous outcome or a resolution outage). It is the
    /// backoff exponent: ADR-040 section 5 counts every deferral there and only sends against the limit.
    /// </summary>
    public int Deferrals { get; private set; }

    public DateTimeOffset? NextAttemptAt { get; private set; }

    public string? LeaseOwner { get; private set; }

    public DateTimeOffset? LeaseUntil { get; private set; }

    /// <summary>The maximum age (ADR-040 section 5): after it the notification is not worth sending.</summary>
    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>The code of the last failure, deferral or suppression. Bounded and lower-case, never a provider message.</summary>
    public string? LastErrorCode { get; private set; }

    public string? ProviderMessageId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When the provider accepted the message. Only <see cref="NotificationStatus.Sent" /> sets it.</summary>
    public DateTimeOffset? SentAt { get; private set; }

    /// <summary>When a terminal state was reached.</summary>
    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>The attempts in order, append-only.</summary>
    public IReadOnlyList<DeliveryAttempt> DeliveryAttempts => _attempts;

    /// <summary>A merchant notification without a recipient: it is expanded into one child per recipient by the worker (ADR-040 section 7).</summary>
    public bool IsFanOutParent => Kind == NotificationKind.MerchantOrderReceived && RecipientSubject is null;

    public bool IsTerminal => Status.IsTerminal();

    /// <summary>Stages a notification to be sent.</summary>
    public static Notification Create(
        Guid id,
        NotificationKind kind,
        string idempotencyKey,
        NotificationOrigin origin,
        Guid? tenantId,
        Guid? orderId,
        string? recipientSubject,
        TemplateData data,
        string culture,
        DateTimeOffset now,
        DateTimeOffset? tokenExpiresAt = null) =>
        Build(id, kind, idempotencyKey, origin, tenantId, orderId, recipientSubject, data, culture, now, MaxAge.ExpiresAt(kind, now, tokenExpiresAt));

    /// <summary>Stages a notification directly as <see cref="NotificationStatus.Suppressed" /> (a stale fact, a policy rule): it is a record of the decision and is never sent.</summary>
    public static Notification CreateSuppressed(
        Guid id,
        NotificationKind kind,
        string idempotencyKey,
        NotificationOrigin origin,
        Guid? tenantId,
        Guid? orderId,
        string? recipientSubject,
        TemplateData data,
        string culture,
        DateTimeOffset now,
        string reasonCode)
    {
        var notification = Build(id, kind, idempotencyKey, origin, tenantId, orderId, recipientSubject, data, culture, now, MaxAge.ExpiresAt(kind, now, null));
        notification.Status = NotificationStatus.Suppressed;
        notification.NextAttemptAt = null;
        notification.CompletedAt = now;
        notification.LastErrorCode = RequireCode(reasonCode);
        return notification;
    }

    /// <summary>One child of a fan-out parent, for one merchant member (ADR-040 section 7). It lives as long as its parent would have.</summary>
    public static Notification CreateMerchantChild(Notification parent, string subject, Guid id, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (!parent.IsFanOutParent)
        {
            throw new InvalidNotificationTransitionException("Only a fan-out parent has children.");
        }

        RequireSubject(subject);
        return Build(
            id,
            NotificationKind.MerchantOrderReceived,
            IdempotencyKeys.MerchantChild(parent.OrderId!.Value, subject),
            new NotificationOrigin(parent.SourceEventId, parent.CorrelationId, parent.CausationId),
            parent.TenantId,
            parent.OrderId,
            subject,
            parent.TemplateData,
            parent.Culture,
            now,
            parent.ExpiresAt);
    }

    /// <summary>
    /// Restores a notification from storage (used by persistence). It trusts the stored values and runs no creation rule: they
    /// were validated when written, and the database constraints guard them. The kind must be one of the catalog.
    /// </summary>
    public static Notification Restore(NotificationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!NotificationKind.TryParse(snapshot.KindKey, out var kind))
        {
            throw new ArgumentException("The stored kind is not in the catalog.", nameof(snapshot));
        }

        var notification = new Notification(kind, TemplateData.Restore(snapshot.TemplateData))
        {
            Id = snapshot.Id,
            IdempotencyKey = snapshot.IdempotencyKey,
            SourceEventId = snapshot.SourceEventId,
            CorrelationId = snapshot.CorrelationId,
            CausationId = snapshot.CausationId,
            TenantId = snapshot.TenantId,
            OrderId = snapshot.OrderId,
            RecipientSubject = snapshot.RecipientSubject,
            TemplateVersion = snapshot.TemplateVersion,
            Culture = snapshot.Culture,
            Status = snapshot.Status,
            Attempts = snapshot.AttemptCount,
            SendBudgetStart = snapshot.SendBudgetStart,
            Deferrals = snapshot.Deferrals,
            NextAttemptAt = snapshot.NextAttemptAt,
            LeaseOwner = snapshot.LeaseOwner,
            LeaseUntil = snapshot.LeaseUntil,
            ExpiresAt = snapshot.ExpiresAt,
            LastErrorCode = snapshot.LastErrorCode,
            ProviderMessageId = snapshot.ProviderMessageId,
            CreatedAt = snapshot.CreatedAt,
            SentAt = snapshot.SentAt,
            CompletedAt = snapshot.CompletedAt,
        };
        notification._attempts.AddRange(snapshot.DeliveryAttempts.OrderBy(attempt => attempt.Number));
        return notification;
    }

    /// <summary>Takes the lease of a due notification, or recovers the lease of a crashed holder.</summary>
    /// <remarks>
    /// A <c>Pending</c> or <c>RetryScheduled</c> notification must be due. A <c>Processing</c> one must have an expired lease
    /// (<c>Processing</c> to <c>Processing</c>): if its last attempt is still in flight, the holder died around the send, so the
    /// attempt counts as ambiguous and the ambiguity rule applies at once.
    /// </remarks>
    public ClaimResult Claim(string leaseOwner, DateTimeOffset leaseUntil, DateTimeOffset now, RetryPolicy policy, IJitterSource jitter)
    {
        RequireOwner(leaseOwner);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(jitter);
        if (leaseUntil <= now)
        {
            throw new ArgumentException("The lease must end in the future.", nameof(leaseUntil));
        }

        switch (Status)
        {
            case NotificationStatus.Pending or NotificationStatus.RetryScheduled:
                if (NextAttemptAt is not { } due || due > now)
                {
                    throw new InvalidNotificationTransitionException("The notification is not due.");
                }

                Status = NotificationStatus.Processing;
                SetLease(leaseOwner, leaseUntil);
                return ClaimResult.Claimed;

            case NotificationStatus.Processing:
                if (LeaseUntil is not { } until || until > now)
                {
                    throw new InvalidNotificationTransitionException("The lease is still held.");
                }

                // Processing to Processing: another worker takes over.
                SetLease(leaseOwner, leaseUntil);
                if (_attempts.Count > 0 && _attempts[^1].Outcome == AttemptOutcome.InFlight)
                {
                    _attempts[^1].Complete(AttemptOutcome.Ambiguous, "lease-expired", null, null, now);
                    ApplyAmbiguity(now, policy, jitter);
                    return ClaimResult.Resolved;
                }

                return ClaimResult.Claimed;

            default:
                throw new InvalidNotificationTransitionException($"A {Status} notification cannot be claimed.");
        }
    }

    /// <summary>Records the subject Order named for a customer notification, so that the history, the preference check and a retry need not ask again.</summary>
    public void AssignRecipientSubject(string leaseOwner, string subject)
    {
        RequireProcessing(leaseOwner);
        RequireSubject(subject);
        if (RecipientRole != RecipientRole.Customer)
        {
            throw new InvalidNotificationTransitionException("Only a customer notification learns its subject from Order.");
        }

        if (RecipientSubject is not null && !string.Equals(RecipientSubject, subject, StringComparison.Ordinal))
        {
            throw new InvalidNotificationTransitionException("The recipient subject never changes.");
        }

        RecipientSubject = subject;
    }

    /// <summary>Writes the in-flight attempt before the send, so that a crash leaves evidence (ADR-040 section 4).</summary>
    public DeliveryAttempt StartAttempt(string leaseOwner, DateTimeOffset now, RetryPolicy policy)
    {
        RequireProcessing(leaseOwner);
        ArgumentNullException.ThrowIfNull(policy);
        if (_attempts.Count > 0 && _attempts[^1].Outcome == AttemptOutcome.InFlight)
        {
            throw new InvalidNotificationTransitionException("An attempt is already in flight.");
        }

        if (!policy.HasSendAttemptsLeft(BudgetAttempts))
        {
            throw new InvalidNotificationTransitionException("No send attempt is left.");
        }

        Attempts++;
        var attempt = DeliveryAttempt.Start(Attempts, now);
        _attempts.Add(attempt);
        return attempt;
    }

    /// <summary>Records the result of the in-flight attempt and moves the notification as the retry and ambiguity rules say (ADR-040 sections 5 and 6).</summary>
    public void RecordOutcome(string leaseOwner, AttemptResult result, DateTimeOffset now, RetryPolicy policy, IJitterSource jitter)
    {
        RequireProcessing(leaseOwner);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(jitter);

        if (result.Outcome == AttemptOutcome.InFlight)
        {
            throw new ArgumentException("A result is never in flight.", nameof(result));
        }

        if (result.ProviderMessageId is not null && result.Outcome != AttemptOutcome.Accepted)
        {
            throw new ArgumentException("Only an accepted attempt has a provider message ID.", nameof(result));
        }

        if (result.ProviderMessageId is { Length: > MaxProviderMessageIdLength })
        {
            throw new ArgumentException("The provider message ID is too long.", nameof(result));
        }

        if (_attempts.Count == 0 || _attempts[^1].Outcome != AttemptOutcome.InFlight)
        {
            throw new InvalidNotificationTransitionException("No attempt is in flight.");
        }

        var code = result.Outcome == AttemptOutcome.Accepted ? null : RequireCode(result.ErrorCode ?? result.Outcome.ToString().ToLowerInvariant());
        _attempts[^1].Complete(result.Outcome, code, result.ProviderMessageId, result.DurationMs, now);

        switch (result.Outcome)
        {
            case AttemptOutcome.Accepted:
                Finish(NotificationStatus.Sent, null, now);
                SentAt = now;
                ProviderMessageId = result.ProviderMessageId;
                break;

            case AttemptOutcome.Transient:
                if (policy.HasSendAttemptsLeft(BudgetAttempts))
                {
                    ScheduleRetry(code!, now, policy, jitter);
                }
                else
                {
                    Finish(NotificationStatus.Failed, "attempts-exhausted", now);
                }

                break;

            case AttemptOutcome.Permanent:
                Finish(NotificationStatus.Failed, code, now);
                break;

            case AttemptOutcome.ConfigurationError:
                Intervene(code!);
                break;

            case AttemptOutcome.Ambiguous:
                ApplyAmbiguity(now, policy, jitter);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(result));
        }
    }

    /// <summary>
    /// An outage of Order, Identity or Tenant &amp; Merchant: the next attempt is scheduled with the same backoff, and no send
    /// attempt is consumed (ADR-040 section 5). The maximum age still bounds it.
    /// </summary>
    public void DeferForResolution(string leaseOwner, string code, DateTimeOffset now, RetryPolicy policy, IJitterSource jitter)
    {
        RequireProcessing(leaseOwner);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(jitter);
        if (_attempts.Count > 0 && _attempts[^1].Outcome == AttemptOutcome.InFlight)
        {
            throw new InvalidNotificationTransitionException("An attempt is in flight.");
        }

        ScheduleRetry(RequireCode(code), now, policy, jitter);
    }

    /// <summary>Deliberately not sent. A repeat of the same suppression is a no-op and returns <see langword="false" />.</summary>
    public bool Suppress(string leaseOwner, string code, DateTimeOffset now) => Conclude(NotificationStatus.Suppressed, leaseOwner, code, now);

    /// <summary>Permanently failed. A repeat is a no-op and returns <see langword="false" />.</summary>
    public bool Fail(string leaseOwner, string code, DateTimeOffset now) => Conclude(NotificationStatus.Failed, leaseOwner, code, now);

    /// <summary>A person must act. A repeat is a no-op and returns <see langword="false" />.</summary>
    public bool RequireIntervention(string leaseOwner, string code, DateTimeOffset now) =>
        Conclude(NotificationStatus.RequiresIntervention, leaseOwner, code, now);

    /// <summary>
    /// The operator requeue: <c>RequiresIntervention</c> back to <c>Pending</c>, due now (ADR-040 section 3). It refuses when the
    /// maximum age has passed: a security email whose content expired is not requeued. A requeue starts a fresh send budget and backoff. A notification that is already
    /// <c>Pending</c> is a no-op. Any other state cannot be requeued, a terminal one least of all.
    /// </summary>
    public RequeueResult Requeue(DateTimeOffset now)
    {
        switch (NotificationTransitions.Evaluate(Status, NotificationStatus.Pending))
        {
            case TransitionVerdict.NoOp:
                return RequeueResult.NoOp;
            case TransitionVerdict.Forbidden:
                throw new InvalidNotificationTransitionException($"A {Status} notification cannot be requeued.");
        }

        if (now >= ExpiresAt)
        {
            return RequeueResult.Expired;
        }

        Status = NotificationStatus.Pending;
        NextAttemptAt = now;
        LastErrorCode = null;
        SendBudgetStart = Attempts;
        Deferrals = 0;
        ClearLease();
        return RequeueResult.Requeued;
    }

    /// <summary>The code of a notification that waited for an operator past its maximum age.</summary>
    public const string InterventionExpiredCode = "intervention-expired";

    /// <summary>
    /// Closes a <c>RequiresIntervention</c> notification whose maximum age has passed: it can no longer be requeued, so it
    /// becomes <c>Failed</c> with <see cref="InterventionExpiredCode" /> (ADR-040 section 3). Returns <see langword="false" />
    /// (and changes nothing) while the age has not passed. Any other state cannot be closed this way.
    /// </summary>
    public bool ExpireIntervention(DateTimeOffset now)
    {
        if (Status != NotificationStatus.RequiresIntervention)
        {
            throw new InvalidNotificationTransitionException($"A {Status} notification is not waiting for an operator.");
        }

        if (now < ExpiresAt)
        {
            return false;
        }

        Finish(NotificationStatus.Failed, InterventionExpiredCode, now);
        return true;
    }

    private static Notification Build(
        Guid id,
        NotificationKind kind,
        string idempotencyKey,
        NotificationOrigin origin,
        Guid? tenantId,
        Guid? orderId,
        string? recipientSubject,
        TemplateData data,
        string culture,
        DateTimeOffset now,
        DateTimeOffset expiresAt)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(data);

        if (id == Guid.Empty)
        {
            throw new ArgumentException("The ID must not be empty.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > IdempotencyKeys.MaxLength)
        {
            throw new ArgumentException("The idempotency key must be 1 to 200 characters.", nameof(idempotencyKey));
        }

        RequireTracing(origin.CorrelationId);
        RequireTracing(origin.CausationId);

        if (string.IsNullOrWhiteSpace(culture) || culture.Length > MaxCultureLength || culture.Any(c => !(char.IsAsciiLetter(c) || c == '-')))
        {
            throw new ArgumentException("The culture must be a language tag of at most 10 letters and hyphens.", nameof(culture));
        }

        if (data.ValidateFor(kind) is { } dataError)
        {
            throw new ArgumentException($"The template data does not fit the kind: {dataError}.", nameof(data));
        }

        if (expiresAt <= now)
        {
            throw new ArgumentException("The notification would be created already expired.", nameof(expiresAt));
        }

        if (kind.IsSecurityEmail)
        {
            if (tenantId is not null || orderId is not null || recipientSubject is not null)
            {
                throw new ArgumentException("A security email has no tenant, order or subject.", nameof(kind));
            }
        }
        else
        {
            if (tenantId is null || tenantId == Guid.Empty || orderId is null || orderId == Guid.Empty)
            {
                throw new ArgumentException("An order notification needs a tenant and an order.", nameof(kind));
            }

            if (recipientSubject is not null && kind != NotificationKind.MerchantOrderReceived)
            {
                throw new ArgumentException("Only a merchant child has its subject at creation; a customer's is learned from Order.", nameof(recipientSubject));
            }

            if (recipientSubject is not null)
            {
                RequireSubject(recipientSubject);
            }
        }

        return new Notification(kind, data)
        {
            Id = id,
            IdempotencyKey = idempotencyKey,
            SourceEventId = origin.SourceEventId,
            CorrelationId = origin.CorrelationId,
            CausationId = origin.CausationId,
            TenantId = tenantId,
            OrderId = orderId,
            RecipientSubject = recipientSubject,
            TemplateVersion = kind.TemplateVersion,
            Culture = culture,
            Status = NotificationStatus.Pending,
            NextAttemptAt = now,
            ExpiresAt = expiresAt,
            CreatedAt = now,
        };
    }

    private bool Conclude(NotificationStatus target, string leaseOwner, string code, DateTimeOffset now)
    {
        RequireCode(code);
        if (NotificationTransitions.Evaluate(Status, target) == TransitionVerdict.NoOp)
        {
            return false;
        }

        RequireProcessing(leaseOwner);
        if (_attempts.Count > 0 && _attempts[^1].Outcome == AttemptOutcome.InFlight)
        {
            throw new InvalidNotificationTransitionException("An attempt is in flight.");
        }

        if (target == NotificationStatus.RequiresIntervention)
        {
            Intervene(code);
        }
        else
        {
            Finish(target, code, now);
        }

        return true;
    }

    private void ApplyAmbiguity(DateTimeOffset now, RetryPolicy policy, IJitterSource jitter)
    {
        var ambiguous = _attempts.Count(attempt => attempt.Outcome == AttemptOutcome.Ambiguous && attempt.Number > SendBudgetStart);
        if (ambiguous >= 2)
        {
            Intervene("ambiguous-twice");
        }
        else if (!policy.HasSendAttemptsLeft(BudgetAttempts))
        {
            // An ambiguous last attempt may have been delivered, so it is not simply "failed".
            Intervene("ambiguous-attempts-exhausted");
        }
        else
        {
            ScheduleRetry("ambiguous", now, policy, jitter);
        }
    }

    private void ScheduleRetry(string code, DateTimeOffset now, RetryPolicy policy, IJitterSource jitter)
    {
        MoveTo(NotificationStatus.RetryScheduled);
        NextAttemptAt = now + policy.NextDelay(Deferrals, jitter);
        Deferrals++;
        LastErrorCode = code;
        ClearLease();
    }

    private void Finish(NotificationStatus terminal, string? code, DateTimeOffset now)
    {
        MoveTo(terminal);
        NextAttemptAt = null;
        CompletedAt = now;
        LastErrorCode = code is null ? null : RequireCode(code);
        ClearLease();
    }

    private void Intervene(string code)
    {
        MoveTo(NotificationStatus.RequiresIntervention);
        NextAttemptAt = null;
        LastErrorCode = RequireCode(code);
        ClearLease();
    }

    private void MoveTo(NotificationStatus target)
    {
        if (NotificationTransitions.Evaluate(Status, target) != TransitionVerdict.Allowed)
        {
            throw new InvalidNotificationTransitionException($"A {Status} notification cannot become {target}.");
        }

        Status = target;
    }

    private void SetLease(string owner, DateTimeOffset until)
    {
        LeaseOwner = owner;
        LeaseUntil = until;
    }

    private void ClearLease()
    {
        LeaseOwner = null;
        LeaseUntil = null;
    }

    private void RequireProcessing(string leaseOwner)
    {
        RequireOwner(leaseOwner);
        if (Status != NotificationStatus.Processing)
        {
            throw new InvalidNotificationTransitionException($"A {Status} notification is not being processed.");
        }

        if (!string.Equals(LeaseOwner, leaseOwner, StringComparison.Ordinal))
        {
            throw new InvalidNotificationTransitionException("The lease is held by another owner.");
        }
    }

    private static void RequireOwner(string leaseOwner)
    {
        if (string.IsNullOrWhiteSpace(leaseOwner) || leaseOwner.Length > MaxLeaseOwnerLength)
        {
            throw new ArgumentException("The lease owner must be 1 to 100 characters.", nameof(leaseOwner));
        }
    }

    private static void RequireSubject(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > MaxSubjectLength || subject.Any(char.IsControl))
        {
            throw new ArgumentException("The subject must be 1 to 128 characters without control characters.", nameof(subject));
        }
    }

    private static void RequireTracing(string? value)
    {
        if (value is { Length: 0 or > MaxCorrelationLength })
        {
            throw new ArgumentException("A tracing ID must be 1 to 64 characters.", nameof(value));
        }
    }

    private static string RequireCode(string code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > MaxCodeLength || code.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')))
        {
            throw new ArgumentException("A code is 1 to 64 lower-case letters, digits and hyphens.", nameof(code));
        }

        return code;
    }
}

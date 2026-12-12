namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>The result of one send, as the worker records it.</summary>
/// <param name="Outcome">Never <see cref="AttemptOutcome.InFlight" />.</param>
/// <param name="ErrorCode">A bounded, lower-case code. Never a message from the provider.</param>
/// <param name="ProviderMessageId">Only with <see cref="AttemptOutcome.Accepted" />.</param>
/// <param name="DurationMs">How long the send took.</param>
public sealed record AttemptResult(AttemptOutcome Outcome, string? ErrorCode, string? ProviderMessageId, int DurationMs);

/// <summary>
/// One send of a notification (ADR-040 section 4). Append-only: it is written <c>InFlight</c> before the send, so a crash
/// leaves evidence, and completed once.
/// </summary>
public sealed class DeliveryAttempt
{
    private DeliveryAttempt()
    {
    }

    /// <summary>The number of the send, from 1.</summary>
    public int Number { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public AttemptOutcome Outcome { get; private set; }

    public string? ErrorCode { get; private set; }

    public int? DurationMs { get; private set; }

    public string? ProviderMessageId { get; private set; }

    /// <summary>Restores an attempt from storage (used by persistence).</summary>
    public static DeliveryAttempt Restore(
        int number,
        DateTimeOffset startedAt,
        DateTimeOffset? completedAt,
        AttemptOutcome outcome,
        string? errorCode,
        int? durationMs,
        string? providerMessageId) => new()
        {
            Number = number,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            Outcome = outcome,
            ErrorCode = errorCode,
            DurationMs = durationMs,
            ProviderMessageId = providerMessageId,
        };

    internal static DeliveryAttempt Start(int number, DateTimeOffset now) => new()
    {
        Number = number,
        StartedAt = now,
        Outcome = AttemptOutcome.InFlight,
    };

    internal void Complete(AttemptOutcome outcome, string? errorCode, string? providerMessageId, int? durationMs, DateTimeOffset now)
    {
        if (Outcome != AttemptOutcome.InFlight)
        {
            throw new InvalidNotificationTransitionException("A completed delivery attempt is never changed.");
        }

        Outcome = outcome;
        ErrorCode = errorCode;
        ProviderMessageId = providerMessageId;
        DurationMs = durationMs;
        CompletedAt = now;
    }
}

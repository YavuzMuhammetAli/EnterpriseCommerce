namespace EnterpriseCommerce.Payment.Domain.Payments;

/// <summary>
/// The timing rules of payment processing (ADR-034 sections 5 and 7): the bounded exponential backoff, the
/// reconciliation timeout, the settle time before a not-found charge is final, and the refund attempt bound.
/// Validated settings; the defaults are the ADR's.
/// </summary>
public sealed record PaymentPolicy
{
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a payment may stay without a definitive outcome (processing, unresolved or refund pending).</summary>
    public TimeSpan ReconciliationTimeout { get; init; } = TimeSpan.FromHours(24);

    /// <summary>How long after its last send a charge must stay not found before it is taken as never executed.</summary>
    public TimeSpan SubmissionSettleTime { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Refund attempts of one round (until an operator requeues) before the payment requires intervention.</summary>
    public int RefundMaxAttempts { get; init; } = 5;

    /// <summary>
    /// The delay before attempt <paramref name="failedAttempts"/> + 1: exponential from the initial backoff, capped,
    /// with ±20 % jitter from <paramref name="jitter"/> (0 to 1).
    /// </summary>
    public TimeSpan Backoff(int failedAttempts, double jitter)
    {
        var exponent = Math.Clamp(failedAttempts - 1, 0, 30);
        var delay = Math.Min(InitialBackoff.TotalMilliseconds * Math.Pow(2, exponent), MaxBackoff.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(delay * (0.8 + (0.4 * Math.Clamp(jitter, 0, 1))));
    }

    public IEnumerable<string> Validate()
    {
        if (InitialBackoff < TimeSpan.FromMilliseconds(10) || InitialBackoff > MaxBackoff)
        {
            yield return "InitialBackoff must be at least 10 ms and at most MaxBackoff.";
        }

        if (MaxBackoff > TimeSpan.FromHours(1))
        {
            yield return "MaxBackoff must be at most 1 hour.";
        }

        if (ReconciliationTimeout < TimeSpan.FromMinutes(1) || ReconciliationTimeout > TimeSpan.FromDays(30))
        {
            yield return "ReconciliationTimeout must be 1 minute to 30 days.";
        }

        if (SubmissionSettleTime < TimeSpan.Zero || SubmissionSettleTime > TimeSpan.FromHours(1))
        {
            yield return "SubmissionSettleTime must be 0 to 1 hour.";
        }

        if (RefundMaxAttempts is < 1 or > 100)
        {
            yield return "RefundMaxAttempts must be 1 to 100.";
        }
    }
}

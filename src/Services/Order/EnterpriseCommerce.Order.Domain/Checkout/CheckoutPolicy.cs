namespace EnterpriseCommerce.Order.Domain.Checkout;

/// <summary>
/// The saga's timing rules (ADR-031 section 6): the reservation timeout, the grace after the payment deadline, the
/// bounded exponential backoff and the attempt bounds. Validated settings; the defaults are the ADR's.
/// </summary>
public sealed record CheckoutPolicy
{
    /// <summary>How long a reservation may stay without a definitive answer before the checkout fails.</summary>
    public TimeSpan ReservationTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Waited after the reservation's expiry before Order closes the payment window, for clock skew.</summary>
    public TimeSpan ExpiryGrace { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Attempts of one state before the saga is stuck.</summary>
    public int MaxAttempts { get; init; } = 50;

    /// <summary>Attempts of the best-effort cart completion before it is abandoned.</summary>
    public int CartCompletionMaxAttempts { get; init; } = 5;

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
        if (ReservationTimeout < TimeSpan.FromSeconds(10) || ReservationTimeout > TimeSpan.FromMinutes(30))
        {
            yield return "ReservationTimeout must be between 10 seconds and 30 minutes.";
        }

        if (ExpiryGrace < TimeSpan.Zero || ExpiryGrace > TimeSpan.FromMinutes(5))
        {
            yield return "ExpiryGrace must be between 0 and 5 minutes.";
        }

        if (InitialBackoff < TimeSpan.FromMilliseconds(10) || InitialBackoff > MaxBackoff)
        {
            yield return "InitialBackoff must be at least 10 ms and at most MaxBackoff.";
        }

        if (MaxBackoff > TimeSpan.FromHours(1))
        {
            yield return "MaxBackoff must be at most 1 hour.";
        }

        if (MaxAttempts is < 1 or > 1000)
        {
            yield return "MaxAttempts must be between 1 and 1000.";
        }

        if (CartCompletionMaxAttempts is < 1 or > 100)
        {
            yield return "CartCompletionMaxAttempts must be between 1 and 100.";
        }
    }
}

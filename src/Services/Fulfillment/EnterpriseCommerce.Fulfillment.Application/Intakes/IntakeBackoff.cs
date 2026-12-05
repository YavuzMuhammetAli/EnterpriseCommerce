namespace EnterpriseCommerce.Fulfillment.Application.Intakes;

/// <summary>
/// The delay before an intake's next attempt (ADR-038 section 3): exponential from 1 second, doubling to a 5-minute cap,
/// with ±20 % jitter. Retried forever, because a paid order must be fulfilled and no deadline applies.
/// </summary>
public static class IntakeBackoff
{
    public static readonly TimeSpan Initial = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan Cap = TimeSpan.FromMinutes(5);
    public const double JitterFraction = 0.2;

    /// <param name="attempts">The number of failed attempts so far, including the one just made (at least 1).</param>
    /// <param name="jitter">A value in [0, 1): 0.5 adds nothing, 0 subtracts 20 %, and values near 1 add nearly 20 %.</param>
    public static TimeSpan Delay(int attempts, double jitter)
    {
        var exponent = Math.Clamp(attempts - 1, 0, 30);
        var seconds = Math.Min(Initial.TotalSeconds * Math.Pow(2, exponent), Cap.TotalSeconds);
        var factor = 1 + ((Math.Clamp(jitter, 0, 1) * 2) - 1) * JitterFraction;
        return TimeSpan.FromSeconds(seconds * factor);
    }
}

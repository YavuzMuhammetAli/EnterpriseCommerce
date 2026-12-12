namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>A source of randomness for the backoff jitter, injectable so tests are deterministic.</summary>
public interface IJitterSource
{
    /// <summary>A value in <c>[0, 1)</c>.</summary>
    double NextUnit();
}

/// <summary>A jitter source over <see cref="Random.Shared" />.</summary>
public sealed class RandomJitterSource : IJitterSource
{
    public double NextUnit() => Random.Shared.NextDouble();
}

/// <summary>
/// The retry rules of ADR-040 section 5: a backoff that starts at 30 seconds, doubles, is capped at 30 minutes and carries
/// plus or minus 20 percent jitter; at most 8 send attempts. The backoff exponent counts every deferral (a send or a
/// resolution outage); the limit counts sends only.
/// </summary>
public sealed class RetryPolicy
{
    public static RetryPolicy Default { get; } = new();

    public TimeSpan BaseDelay { get; } = TimeSpan.FromSeconds(30);

    public TimeSpan MaxDelay { get; } = TimeSpan.FromMinutes(30);

    /// <summary>The jitter as a fraction of the delay: 0.2 means plus or minus 20 percent.</summary>
    public double JitterFraction { get; } = 0.2;

    /// <summary>The most send attempts of one notification.</summary>
    public int MaxSendAttempts { get; } = 8;

    /// <summary>
    /// The delay before the next attempt. <paramref name="deferrals" /> is the number of deferrals made before this one, so
    /// the first retry uses 0. The result is jittered first and then hard-capped at <see cref="MaxDelay" />.
    /// </summary>
    public TimeSpan NextDelay(int deferrals, IJitterSource jitter)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deferrals);
        ArgumentNullException.ThrowIfNull(jitter);

        // 2^20 times the base is far over the cap, so a larger exponent changes nothing and cannot overflow.
        var exponent = Math.Min(deferrals, 20);
        var nominalSeconds = Math.Min(BaseDelay.TotalSeconds * Math.Pow(2, exponent), MaxDelay.TotalSeconds);
        var unit = Math.Clamp(jitter.NextUnit(), 0d, 1d);
        var factor = 1 + (JitterFraction * ((2 * unit) - 1));
        var seconds = Math.Min(nominalSeconds * factor, MaxDelay.TotalSeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Whether a send attempt may still start after <paramref name="sendAttempts" /> sends.</summary>
    public bool HasSendAttemptsLeft(int sendAttempts) => sendAttempts < MaxSendAttempts;
}

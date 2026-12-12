namespace EnterpriseCommerce.Notification.Infrastructure.Processing;

/// <summary>
/// A bound that an outbound call of one delivery makes (an SMTP send, an HTTP call to Order, Identity or Tenant &amp; Merchant).
/// M4 and M5 register one per adapter, so the lease can be validated against them.
/// </summary>
/// <param name="Name">For the validation message only, for example <c>smtp</c>.</param>
/// <param name="Timeout">The call's own timeout: no call outlives it.</param>
internal sealed record OutboundTimeoutDeclaration(string Name, TimeSpan Timeout);

/// <summary>The delivery worker's settings (ADR-040 section 4). Configuration section <c>Notification:Delivery</c>.</summary>
internal sealed class NotificationDeliveryOptions
{
    public const string SectionName = "Notification:Delivery";

    /// <summary>How many times the longest declared outbound timeout the lease must be at least.</summary>
    public const int LeaseToTimeoutRatio = 2;

    public bool Enabled { get; set; } = true;

    /// <summary>The pause between claims while nothing is due (with plus or minus 20 percent jitter). 100 ms to 1 minute.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Notifications claimed at once. 1 to 200.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>
    /// How long a claim holds a notification; a crashed holder's notifications are claimable after it. 10 seconds to 10 minutes.
    /// <b>The lease must comfortably exceed the longest outbound timeout</b> (at least twice the longest declared one):
    /// a worker that is still waiting for the provider when its lease ends would see its result discarded, and the
    /// recovery would then count its in-flight attempt as ambiguous and send again.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Notifications processed in parallel per instance. 1 to 32.</summary>
    public int MaxParallelism { get; set; } = 4;

    /// <summary>The age of the oldest due notification after which <c>/health/delivery</c> is degraded. 1 minute to 7 days.</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often the backlog is counted for the gauges and the health check. 1 second to 10 minutes.</summary>
    public TimeSpan BacklogInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How often the encrypted content past its expiry is deleted (ADR-042 section 4). 10 seconds to 1 hour.</summary>
    public TimeSpan ContentSweepInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The errors of the settings. <paramref name="outboundTimeouts" /> are the declarations of the registered adapters; none yet means no constraint.</summary>
    public IEnumerable<string> Validate(IEnumerable<OutboundTimeoutDeclaration> outboundTimeouts)
    {
        ArgumentNullException.ThrowIfNull(outboundTimeouts);

        if (PollInterval < TimeSpan.FromMilliseconds(100) || PollInterval > TimeSpan.FromMinutes(1))
        {
            yield return $"{SectionName}:PollInterval must be 100 milliseconds to 1 minute.";
        }

        if (BatchSize is < 1 or > 200)
        {
            yield return $"{SectionName}:BatchSize must be 1 to 200.";
        }

        if (LeaseDuration < TimeSpan.FromSeconds(10) || LeaseDuration > TimeSpan.FromMinutes(10))
        {
            yield return $"{SectionName}:LeaseDuration must be 10 seconds to 10 minutes.";
        }

        if (MaxParallelism is < 1 or > 32)
        {
            yield return $"{SectionName}:MaxParallelism must be 1 to 32.";
        }

        if (StaleAfter < TimeSpan.FromMinutes(1) || StaleAfter > TimeSpan.FromDays(7))
        {
            yield return $"{SectionName}:StaleAfter must be 1 minute to 7 days.";
        }

        if (BacklogInterval < TimeSpan.FromSeconds(1) || BacklogInterval > TimeSpan.FromMinutes(10))
        {
            yield return $"{SectionName}:BacklogInterval must be 1 second to 10 minutes.";
        }

        if (ContentSweepInterval < TimeSpan.FromSeconds(10) || ContentSweepInterval > TimeSpan.FromHours(1))
        {
            yield return $"{SectionName}:ContentSweepInterval must be 10 seconds to 1 hour.";
        }

        foreach (var declaration in outboundTimeouts)
        {
            if (LeaseDuration < declaration.Timeout * LeaseToTimeoutRatio)
            {
                yield return $"{SectionName}:LeaseDuration ({LeaseDuration}) must be at least {LeaseToTimeoutRatio} times the {declaration.Name} timeout ({declaration.Timeout}).";
            }
        }
    }
}

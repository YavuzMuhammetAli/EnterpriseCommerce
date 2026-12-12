using System.Diagnostics.Metrics;

namespace EnterpriseCommerce.Notification.Application.Common;

/// <summary>
/// The service's meters (ADR-040 section 11). Every tag has a small, closed set of values: an outcome or a suppression
/// reason, never a notification, order, tenant, subject or address. Exported once the observability phase wires an exporter;
/// tests observe them with a <see cref="MeterListener" />.
/// </summary>
public static class NotificationMetrics
{
    public const string MeterName = "EnterpriseCommerce.Notification";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("notification.attempts", description: "Send attempts by outcome.");
    private static readonly Counter<long> Deliveries = Meter.CreateCounter<long>("notification.deliveries", description: "Processed notifications by delivery outcome.");
    private static readonly Counter<long> Suppressed = Meter.CreateCounter<long>("notification.suppressed", description: "Notifications deliberately not sent, by reason.");
    private static readonly Counter<long> InterventionsExpired = Meter.CreateCounter<long>("notification.interventions_expired", description: "Notifications that waited for an operator past their maximum age and were closed as failed.");
    private static readonly Counter<long> Handovers = Meter.CreateCounter<long>("notification.security_email.handovers", description: "Security-email handovers received from Identity, by outcome.");
    private static readonly Counter<long> RateLimited = Meter.CreateCounter<long>("notification.api.rate_limited", description: "Public requests refused by the per-subject rate limit.");
    private static readonly Histogram<double> ProviderDuration = Meter.CreateHistogram<double>("notification.provider.duration", unit: "ms", description: "How long the email provider took per send attempt.");

    private static Func<NotificationBacklog>? _backlog;

    static NotificationMetrics()
    {
        Meter.CreateObservableGauge("notification.pending", () => _backlog?.Invoke().Pending ?? 0, description: "Notifications awaiting a send (pending or scheduled for retry).");
        Meter.CreateObservableGauge(
            "notification.oldest_pending_age_seconds",
            () => _backlog?.Invoke().OldestPendingAgeSeconds ?? 0,
            unit: "s",
            description: "How long the oldest due notification has been waiting.");
        Meter.CreateObservableGauge("notification.requires_intervention", () => _backlog?.Invoke().RequiresIntervention ?? 0, description: "Notifications that need an operator.");
    }

    /// <summary>The source of the gauges: the delivery worker's last observation.</summary>
    public static void ObserveBacklog(Func<NotificationBacklog> backlog) => _backlog = backlog;

    public static void RecordAttempt(string outcome) => Attempts.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordDelivery(string outcome) => Deliveries.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordSuppressed(string reason) => Suppressed.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public static void RecordInterventionsExpired(long count) => InterventionsExpired.Add(count);

    /// <summary>One security-email handover answered: <c>accepted</c>, <c>replayed</c>, <c>key-reuse</c> or <c>invalid</c>.</summary>
    public static void RecordHandover(string outcome) => Handovers.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>One public request answered <c>429</c>. No tag: a subject is never a label.</summary>
    public static void RecordRateLimited() => RateLimited.Add(1);

    public static void RecordProviderDuration(TimeSpan duration) => ProviderDuration.Record(duration.TotalMilliseconds);
}

/// <summary>The backlog, as the delivery worker last observed it.</summary>
/// <param name="Pending">Pending and retry-scheduled notifications.</param>
/// <param name="OldestPendingAgeSeconds">How long the oldest <b>due</b> one has been due (0 when none is).</param>
/// <param name="RequiresIntervention">Notifications waiting for an operator.</param>
public sealed record NotificationBacklog(long Pending, double OldestPendingAgeSeconds, long RequiresIntervention);

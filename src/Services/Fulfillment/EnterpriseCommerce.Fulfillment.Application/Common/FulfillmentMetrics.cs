using System.Diagnostics.Metrics;

namespace EnterpriseCommerce.Fulfillment.Application.Common;

/// <summary>
/// The service's meters (ADR-037 section 10). Every tag has a bounded set of values: an action, an outcome, an effect or
/// a result, never a fulfillment, order, customer, tenant or subject. Exported once the observability phase wires an
/// exporter; tests observe them with a <see cref="MeterListener"/>.
/// </summary>
public static class FulfillmentMetrics
{
    public const string MeterName = "EnterpriseCommerce.Fulfillment";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Created = Meter.CreateCounter<long>("fulfillment.created", description: "Fulfillments created from confirmed orders.");
    private static readonly Counter<long> Transitions = Meter.CreateCounter<long>("fulfillment.transitions", description: "Merchant actions by action and outcome.");
    private static readonly Counter<long> Conflicts = Meter.CreateCounter<long>("fulfillment.conflicts", description: "Writes refused by a database concurrency rule, by action.");
    private static readonly Counter<long> Closures = Meter.CreateCounter<long>("fulfillment.closures", description: "Order facts applied, by fact and effect.");
    private static readonly Counter<long> IntakeAttempts = Meter.CreateCounter<long>("fulfillment.intake.attempts", description: "Intake snapshot attempts by outcome.");
    private static readonly Counter<long> MembershipChecks = Meter.CreateCounter<long>("fulfillment.membership_checks", description: "Membership verdicts by result.");

    private static Func<IntakeBacklog>? _backlog;

    static FulfillmentMetrics()
    {
        Meter.CreateObservableGauge("fulfillment.intake.pending", () => _backlog?.Invoke().Pending ?? 0, description: "Intakes awaiting their snapshot.");
        Meter.CreateObservableGauge(
            "fulfillment.intake.oldest_pending_age_seconds",
            () => _backlog?.Invoke().OldestPendingAgeSeconds ?? 0,
            unit: "s",
            description: "The age of the oldest intake awaiting its snapshot.");
    }

    public static void RecordCreated() => Created.Add(1);

    public static void RecordTransition(string action, string outcome) =>
        Transitions.Add(1, new KeyValuePair<string, object?>("action", action), new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordConflict(string action) => Conflicts.Add(1, new KeyValuePair<string, object?>("action", action));

    public static void RecordClosure(string fact, string effect) =>
        Closures.Add(1, new KeyValuePair<string, object?>("fact", fact), new KeyValuePair<string, object?>("effect", effect));

    public static void RecordIntakeAttempt(string outcome) => IntakeAttempts.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordMembershipCheck(string result) => MembershipChecks.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <summary>The source of the backlog gauges: the intake worker's last observation.</summary>
    public static void ObserveBacklog(Func<IntakeBacklog> backlog) => _backlog = backlog;
}

/// <summary>The intake backlog, as the worker last observed it.</summary>
public sealed record IntakeBacklog(long Pending, double OldestPendingAgeSeconds);

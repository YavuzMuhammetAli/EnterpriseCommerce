using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace EnterpriseCommerce.Order.Application.Common;

/// <summary>
/// The service's meters (ORDER_OPERATIONS.md section 4). Every tag has a bounded set of values: an outcome, a step, a
/// dependency or an operation, never a customer, order, reservation, tenant or client. Exported once the observability
/// phase wires an exporter; tests observe them with a <see cref="MeterListener"/>.
/// </summary>
public static class OrderMetrics
{
    public const string MeterName = "EnterpriseCommerce.Order";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Checkouts = Meter.CreateCounter<long>("order.checkouts", description: "Checkout requests by outcome.");
    private static readonly Counter<long> SagaSteps = Meter.CreateCounter<long>("order.saga.steps", description: "Saga step results by step and result.");
    private static readonly Counter<long> Compensations = Meter.CreateCounter<long>("order.compensations", description: "Reservation releases by outcome.");
    private static readonly Counter<long> Cancellations = Meter.CreateCounter<long>("order.cancellations", description: "Cancellation requests by outcome.");
    private static readonly Counter<long> ExpiredEvents = Meter.CreateCounter<long>("order.reservation_expired_events", description: "ReservationExpired facts applied, by effect.");
    private static readonly Counter<long> PaymentRequests = Meter.CreateCounter<long>("order.payment_requests", description: "Customer payment requests by outcome.");
    private static readonly Counter<long> PaymentResults = Meter.CreateCounter<long>("order.payment_results", description: "PaymentSucceeded and PaymentFailed facts applied, by fact and effect.");
    private static readonly Histogram<double> DependencyDuration = Meter.CreateHistogram<double>(
        "order.dependency.duration", unit: "ms", description: "Calls to Cart, Catalog and Inventory by dependency, operation and outcome.");

    private static Func<SagaBacklog>? _backlog;

    static OrderMetrics()
    {
        Meter.CreateObservableGauge("order.saga.active", () => _backlog?.Invoke().Active ?? 0, description: "Sagas with work still due (not completed, not stuck).");
        Meter.CreateObservableGauge("order.saga.stuck", () => _backlog?.Invoke().Stuck ?? 0, description: "Sagas stopped for an operator.");
        Meter.CreateObservableGauge(
            "order.saga.oldest_active_age_seconds",
            () => _backlog?.Invoke().OldestActiveAgeSeconds ?? 0,
            unit: "s",
            description: "The age of the oldest saga with a remote step in progress.");
    }

    public static void RecordCheckout(string outcome) => Checkouts.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordSagaStep(string step, string result) =>
        SagaSteps.Add(1, new KeyValuePair<string, object?>("step", step), new KeyValuePair<string, object?>("result", result));

    public static void RecordCompensation(string outcome) => Compensations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordCancellation(string outcome) => Cancellations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordReservationExpired(string effect) => ExpiredEvents.Add(1, new KeyValuePair<string, object?>("effect", effect));

    public static void RecordPaymentRequest(string outcome) => PaymentRequests.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordPaymentResult(string fact, string effect) =>
        PaymentResults.Add(1, new KeyValuePair<string, object?>("fact", fact), new KeyValuePair<string, object?>("effect", effect));

    public static void RecordDependency(string dependency, string operation, string outcome, TimeSpan elapsed) =>
        DependencyDuration.Record(
            elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("dependency", dependency),
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>Starts a timer for <see cref="RecordDependency"/>.</summary>
    public static long Start() => Stopwatch.GetTimestamp();

    public static TimeSpan Since(long started) => Stopwatch.GetElapsedTime(started);

    /// <summary>The source of the saga backlog gauges: the worker's last observation.</summary>
    public static void ObserveBacklog(Func<SagaBacklog> backlog) => _backlog = backlog;
}

/// <summary>The saga backlog, as the worker last observed it.</summary>
public sealed record SagaBacklog(long Active, long Stuck, double OldestActiveAgeSeconds);

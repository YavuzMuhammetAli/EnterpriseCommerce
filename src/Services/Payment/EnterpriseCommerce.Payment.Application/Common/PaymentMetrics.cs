using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace EnterpriseCommerce.Payment.Application.Common;

/// <summary>
/// The service's meters (PAYMENT_OPERATIONS.md section 4). Every tag has a bounded set of values: an operation, an
/// outcome, a status, a reason or a provider name, never a payment, order, customer, tenant or client. Exported once the
/// observability phase wires an exporter; tests observe them with a <see cref="MeterListener"/>.
/// </summary>
public static class PaymentMetrics
{
    public const string MeterName = "EnterpriseCommerce.Payment";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Creations = Meter.CreateCounter<long>("payment.creations", description: "Payment creation requests by outcome.");
    private static readonly Counter<long> Transitions = Meter.CreateCounter<long>("payment.transitions", description: "Payment status changes by target status and reason.");
    private static readonly Counter<long> Steps = Meter.CreateCounter<long>("payment.steps", description: "Processing steps by action and result.");
    private static readonly Counter<long> OrderFacts = Meter.CreateCounter<long>("payment.order_facts", description: "Order closures and confirmations applied, by fact and effect.");
    private static readonly Histogram<double> ProviderDuration = Meter.CreateHistogram<double>(
        "payment.provider.duration", unit: "ms", description: "Provider calls by provider, operation and answer.");

    private static Func<PaymentBacklog>? _backlog;

    static PaymentMetrics()
    {
        Meter.CreateObservableGauge("payment.unresolved", () => _backlog?.Invoke().Unresolved ?? 0, description: "Payments being reconciled (processing or unresolved).");
        Meter.CreateObservableGauge("payment.refund_pending", () => _backlog?.Invoke().RefundPending ?? 0, description: "Payments with a refund in progress.");
        Meter.CreateObservableGauge("payment.requires_intervention", () => _backlog?.Invoke().RequiresIntervention ?? 0, description: "Payments stopped for an operator.");
        Meter.CreateObservableGauge("payment.awaiting_order_outcome", () => _backlog?.Invoke().AwaitingOrderOutcome ?? 0, description: "Succeeded payments whose order outcome is not known yet.");
        Meter.CreateObservableGauge(
            "payment.oldest_unresolved_age_seconds",
            () => _backlog?.Invoke().OldestUnresolvedAgeSeconds ?? 0,
            unit: "s",
            description: "The age of the oldest payment without a definitive outcome.");
    }

    public static void RecordCreation(string outcome) => Creations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordTransition(string status, string? reason) =>
        Transitions.Add(1, new KeyValuePair<string, object?>("status", status), new KeyValuePair<string, object?>("reason", reason ?? "none"));

    public static void RecordStep(string action, string result) =>
        Steps.Add(1, new KeyValuePair<string, object?>("action", action), new KeyValuePair<string, object?>("result", result));

    public static void RecordOrderFact(string fact, string effect) =>
        OrderFacts.Add(1, new KeyValuePair<string, object?>("fact", fact), new KeyValuePair<string, object?>("effect", effect));

    public static void RecordProviderCall(string provider, string operation, string answer, TimeSpan elapsed) =>
        ProviderDuration.Record(
            elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("provider", provider),
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("answer", answer));

    public static long Start() => Stopwatch.GetTimestamp();

    public static TimeSpan Since(long started) => Stopwatch.GetElapsedTime(started);

    /// <summary>The source of the backlog gauges: the worker's last observation.</summary>
    public static void ObserveBacklog(Func<PaymentBacklog> backlog) => _backlog = backlog;
}

/// <summary>The payment backlog, as the worker last observed it.</summary>
public sealed record PaymentBacklog(long Unresolved, long RefundPending, long RequiresIntervention, long AwaitingOrderOutcome, double OldestUnresolvedAgeSeconds);

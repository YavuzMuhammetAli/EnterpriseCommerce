using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

/// <summary>What the consumer last observed, for its health check and gauges.</summary>
public sealed class InboxConsumerState(TimeProvider time)
{
    private readonly Lock _lock = new();
    private bool _running;
    private bool _disabled;
    private DateTimeOffset? _lastPollAt;
    private DateTimeOffset? _retryingUntil;
    private long _lag;
    private string? _lastError;

    public (bool Running, bool Disabled, DateTimeOffset? LastPollAt, DateTimeOffset? RetryingUntil, long Lag, string? LastError) Current
    {
        get
        {
            lock (_lock)
            {
                return (_running, _disabled, _lastPollAt, _retryingUntil, _lag, _lastError);
            }
        }
    }

    public void Disabled()
    {
        lock (_lock)
        {
            _disabled = true;
        }
    }

    public void Started()
    {
        lock (_lock)
        {
            _running = true;
        }
    }

    public void Stopped()
    {
        lock (_lock)
        {
            _running = false;
        }
    }

    public void Polled(long lag)
    {
        lock (_lock)
        {
            _lastPollAt = time.GetUtcNow();
            _lag = lag;
        }
    }

    public void Retrying(DateTimeOffset until, string error)
    {
        lock (_lock)
        {
            _retryingUntil = until;
            _lastError = error;
        }
    }

    public void Recovered()
    {
        lock (_lock)
        {
            _retryingUntil = null;
            _lastError = null;
        }
    }
}

/// <summary>
/// The consumer's meters, one meter per consumer (ADR-033 section 4). Tags are bounded: an outcome, a reason or an event
/// type the consumer knows (any other is counted as <c>other</c>), never an event, tenant or correlation ID.
/// </summary>
public sealed class InboxConsumerMetrics
{
    private static readonly ConcurrentDictionary<string, InboxConsumerMetrics> Instances = new(StringComparer.Ordinal);

    private InboxConsumerState? _observed;

    private InboxConsumerMetrics(string meterName)
    {
        var meter = new Meter(meterName);
        Messages = meter.CreateCounter<long>("consumer.messages", unit: "{message}", description: "Messages finished, by outcome and event type.");
        DeadLettered = meter.CreateCounter<long>("consumer.dead_lettered", unit: "{message}", description: "Messages sent to the dead-letter topic, by reason kind.");
        Retries = meter.CreateCounter<long>("consumer.retries", unit: "{attempt}", description: "Retried attempts, by kind (transient, processing, dead-letter).");
        UnknownValues = meter.CreateCounter<long>("consumer.unknown_values", unit: "{value}", description: "Unknown open-set values, by property.");
        meter.CreateObservableGauge("consumer.lag", () => _observed?.Current.Lag ?? 0, unit: "{message}", description: "Messages behind the high watermark on the assigned partitions.");
        meter.CreateObservableGauge("consumer.running", () => _observed?.Current.Running == true ? 1 : 0);
    }

    public Counter<long> Messages { get; }

    public Counter<long> DeadLettered { get; }

    public Counter<long> Retries { get; }

    public Counter<long> UnknownValues { get; }

    public static InboxConsumerMetrics For(string meterName) => Instances.GetOrAdd(meterName, name => new InboxConsumerMetrics(name));

    public void Observe(InboxConsumerState state) => _observed = state;
}

/// <summary>
/// The consumer's health check (ADR-033 section 4): <c>Degraded</c> when an enabled consumer is not running, has not
/// polled within <see cref="InboxConsumerOptions.StaleAfter"/>, or is retrying a message. Never part of readiness.
/// </summary>
public sealed class InboxConsumerHealthCheck(InboxConsumerState state, IOptions<InboxConsumerOptions> options, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var current = state.Current;
        if (current.Disabled)
        {
            return Task.FromResult(HealthCheckResult.Healthy("The consumer is disabled by configuration."));
        }

        var now = time.GetUtcNow();
        var problem =
            !current.Running ? "The consumer is not running."
            : current.LastPollAt is not { } polled || now - polled > options.Value.StaleAfter ? "The consumer has not polled recently."
            : current.RetryingUntil is { } until && until > now ? "The consumer is retrying a message."
            : null;
        return Task.FromResult(problem is null ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded(problem));
    }
}

using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.Infrastructure.Processing;

/// <summary>This instance's wake-up for its own worker (latency only: the database is the queue).</summary>
internal sealed class DeliveryWakeSignal : IDeliveryWakeSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Wake()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake-up is already pending.
        }
    }

    /// <summary>Waits for a wake-up or the timeout, whichever comes first.</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => _signal.WaitAsync(timeout, cancellationToken);
}

/// <summary>What the worker last observed, for the gauges and <c>/health/delivery</c>.</summary>
internal sealed class DeliveryWorkerState(TimeProvider time)
{
    private readonly Lock _lock = new();
    private NotificationBacklog _backlog = new(0, 0, 0);
    private DateTimeOffset? _lastCycleAt;
    private bool _failing;

    public NotificationBacklog Backlog
    {
        get
        {
            lock (_lock)
            {
                return _backlog;
            }
        }
    }

    public (DateTimeOffset? LastCycleAt, bool Failing) Status
    {
        get
        {
            lock (_lock)
            {
                return (_lastCycleAt, _failing);
            }
        }
    }

    public void CycleCompleted()
    {
        lock (_lock)
        {
            _lastCycleAt = time.GetUtcNow();
            _failing = false;
        }
    }

    public void CycleFailed()
    {
        lock (_lock)
        {
            _failing = true;
        }
    }

    public void Observed(NotificationBacklog backlog)
    {
        lock (_lock)
        {
            _backlog = backlog;
        }
    }
}

/// <summary>
/// One worker cycle: claims due notifications and processes each with bounded parallelism (ADR-040 section 4). Every item gets
/// its own scope and <see cref="DeliveryProcessor" />; the processor's writes are conditional on the lease. A failure on one
/// item never stops the others: its lease expires and any instance recovers it.
/// </summary>
internal sealed partial class DeliveryRunner(
    DeliveryClaimStore claims,
    IServiceScopeFactory scopes,
    IOptions<NotificationDeliveryOptions> options,
    ILogger<DeliveryRunner> logger)
{
    /// <summary>Claims and processes one batch. Returns how many notifications were claimed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var due = await claims.ClaimAsync(settings.BatchSize, settings.LeaseDuration, cancellationToken);

        // Not the stopping token: a delivery in flight finishes, bounded by its adapters' own timeouts (which the lease covers).
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = settings.MaxParallelism }, async (claim, _) =>
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var outcome = await scope.ServiceProvider.GetRequiredService<DeliveryProcessor>().ProcessAsync(claim, CancellationToken.None);
                NotificationMetrics.RecordDelivery(outcome.ToString().ToLowerInvariant());
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A database outage, or a defect: either way nothing was concluded, the lease expires and the row is recovered
                // (an attempt in flight then counts as ambiguous). The exception type is logged, never its message.
                NotificationMetrics.RecordDelivery("error");
                LogDeliveryFailed(logger, claim.NotificationId, exception.GetType().Name);
            }
        });
        return due.Count;
    }

    [LoggerMessage(EventId = 10100, Level = LogLevel.Warning, Message = "Processing notification {NotificationId} failed ({ExceptionType}); its lease expires and the notification is recovered")]
    private static partial void LogDeliveryFailed(ILogger logger, Guid notificationId, string exceptionType);
}

/// <summary>
/// The delivery worker (ADR-040 section 4): on every instance, with no leader, it claims due notifications in bounded batches
/// and processes them with bounded parallelism, wakes early when this instance stages one, and deletes expired
/// security-email content. On shutdown it claims no new batch and lets the deliveries in flight finish.
/// </summary>
internal sealed partial class DeliveryWorker(
    DeliveryRunner runner,
    DeliveryClaimStore claims,
    IOptions<NotificationDeliveryOptions> options,
    DeliveryWorkerState state,
    DeliveryWakeSignal wake,
    TimeProvider time,
    ILogger<DeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            LogDisabled(logger);
            return;
        }

        NotificationMetrics.ObserveBacklog(() => state.Backlog);
        var nextBacklogAt = DateTimeOffset.MinValue;
        var nextSweepAt = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            var claimed = 0;
            try
            {
                if (time.GetUtcNow() >= nextBacklogAt)
                {
                    state.Observed(await claims.CountAsync(stoppingToken));
                    nextBacklogAt = time.GetUtcNow() + settings.BacklogInterval;
                }

                if (time.GetUtcNow() >= nextSweepAt)
                {
                    var swept = await claims.SweepContentAsync(stoppingToken);
                    nextSweepAt = time.GetUtcNow() + settings.ContentSweepInterval;
                    if (swept > 0)
                    {
                        LogContentSwept(logger, swept);
                    }

                    var expired = await claims.ExpireInterventionsAsync(stoppingToken);
                    if (expired > 0)
                    {
                        LogInterventionsExpired(logger, expired);
                    }
                }

                claimed = await runner.RunOnceAsync(stoppingToken);
                state.CycleCompleted();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is DataStoreUnavailableException || SqlServerErrors.IsSqlServerFailure(exception))
            {
                state.CycleFailed();
                LogCycleFailed(logger, exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A defect must not stop the worker, which would stop the host: report it and go on.
                state.CycleFailed();
                LogCycleCrashed(logger, exception);
            }

            if (claimed < settings.BatchSize)
            {
                try
                {
                    await wake.WaitAsync(settings.PollInterval * (0.8 + (0.4 * Random.Shared.NextDouble())), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    [LoggerMessage(EventId = 10110, Level = LogLevel.Warning, Message = "The delivery worker is disabled (Notification:Delivery:Enabled=false): due notifications wait")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 10111, Level = LogLevel.Warning, Message = "A delivery worker cycle failed on the database; it retries after the poll interval")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10112, Level = LogLevel.Error, Message = "A delivery worker cycle failed unexpectedly; it retries after the poll interval")]
    private static partial void LogCycleCrashed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10114, Level = LogLevel.Warning, Message = "Closed {Count} notifications that waited for an operator past their maximum age (intervention-expired)")]
    private static partial void LogInterventionsExpired(ILogger logger, int count);

    [LoggerMessage(EventId = 10113, Level = LogLevel.Information, Message = "Deleted {Count} expired security-email contents")]
    private static partial void LogContentSwept(ILogger logger, int count);
}

/// <summary>
/// <c>/health/delivery</c> (ADR-040 section 11): <c>Degraded</c> when the worker is disabled, failing or silent, when the oldest
/// due notification waits longer than <see cref="NotificationDeliveryOptions.StaleAfter" />, or when any notification needs an
/// operator. Never part of readiness: a provider outage must not take the service out of rotation.
/// </summary>
internal sealed class DeliveryHealthCheck(DeliveryWorkerState state, IOptions<NotificationDeliveryOptions> options, TimeProvider time) : IHealthCheck
{
    public const string Tag = "delivery";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var (lastCycle, failing) = state.Status;
        var silentFor = lastCycle is { } at ? time.GetUtcNow() - at : (TimeSpan?)null;
        var backlog = state.Backlog;
        var problem =
            !settings.Enabled ? "The delivery worker is disabled."
            : failing ? "The delivery worker's last cycle failed."
            : silentFor is null || silentFor > settings.PollInterval + settings.LeaseDuration ? "The delivery worker has not completed a cycle recently."
            : backlog.OldestPendingAgeSeconds > settings.StaleAfter.TotalSeconds ? "A notification has waited for delivery for too long."
            : backlog.RequiresIntervention > 0 ? "A notification needs an operator."
            : null;
        return Task.FromResult(problem is null ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded(problem));
    }
}

using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Application.Payments;
using EnterpriseCommerce.Payment.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Payment.Infrastructure.Processing;

/// <summary>The payment worker's settings (ADR-034 section 7). Configuration section <c>Payment:Worker</c>.</summary>
internal sealed class PaymentWorkerOptions
{
    public const string SectionName = "Payment:Worker";

    public bool Enabled { get; set; } = true;

    /// <summary>The pause between claims while no payment is due (with ±20 % jitter). 100 ms to 1 minute.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Payments claimed at once. 1 to 200.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>How long a claim holds a payment; a crashed holder's payments are claimable after it. 10 seconds to 10 minutes.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Payments processed in parallel per instance. 1 to 32.</summary>
    public int MaxParallelism { get; set; } = 4;

    /// <summary>The age of an unresolved or refund-pending payment after which <c>/health/payments</c> is degraded. 1 minute to 7 days.</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The age of a succeeded payment without an order outcome after which <c>/health/payments</c> is degraded. 1 minute to 7 days.</summary>
    public TimeSpan OutcomeStaleAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How often the backlog is counted for the gauges and the health check. 1 second to 10 minutes.</summary>
    public TimeSpan BacklogInterval { get; set; } = TimeSpan.FromSeconds(15);

    public IEnumerable<string> Validate()
    {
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

        if (StaleAfter < TimeSpan.FromMinutes(1) || StaleAfter > TimeSpan.FromDays(7) || OutcomeStaleAfter < TimeSpan.FromMinutes(1) || OutcomeStaleAfter > TimeSpan.FromDays(7))
        {
            yield return $"{SectionName}:StaleAfter and OutcomeStaleAfter must be 1 minute to 7 days.";
        }

        if (BacklogInterval < TimeSpan.FromSeconds(1) || BacklogInterval > TimeSpan.FromMinutes(10))
        {
            yield return $"{SectionName}:BacklogInterval must be 1 second to 10 minutes.";
        }
    }
}

/// <summary>The backlog the worker counts, with the age of the oldest succeeded payment without an order outcome.</summary>
internal sealed record WorkerBacklog(PaymentBacklog Backlog, double OldestAwaitingOutcomeAgeSeconds);

/// <summary>
/// Claims due payments on SQL Server's clock (ADR-034 section 7), the technique of Order's saga worker: every instance
/// may claim, <c>READPAST</c> skips rows another claim or write holds, and a claim sets a lease that the step runner
/// checks before it writes. A payment is due when its next attempt is due and its lease is free or expired.
/// </summary>
internal sealed class PaymentClaimStore(IServiceScopeFactory scopes)
{
    private const string ClaimSql = """
        SET LOCK_TIMEOUT 5000;
        WITH due AS (
            SELECT TOP (@batch) [Id]
            FROM [Payments] WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE [NextAttemptAt] IS NOT NULL
              AND [NextAttemptAt] <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
              AND ([LeaseExpiresAt] IS NULL OR [LeaseExpiresAt] < TODATETIMEOFFSET(SYSUTCDATETIME(), 0))
            ORDER BY [NextAttemptAt])
        UPDATE [p]
        SET [LeaseOwner] = @owner, [LeaseExpiresAt] = DATEADD(millisecond, @leaseMilliseconds, TODATETIMEOFFSET(SYSUTCDATETIME(), 0))
        OUTPUT inserted.[Id]
        FROM [Payments] AS [p] INNER JOIN due ON [p].[Id] = due.[Id];
        """;

    private const string BacklogSql = """
        SELECT
            COUNT_BIG(CASE WHEN [Status] IN ('Initiated', 'Processing', 'Unresolved') THEN 1 END),
            COUNT_BIG(CASE WHEN [Status] = 'RefundPending' THEN 1 END),
            COUNT_BIG(CASE WHEN [Status] = 'RequiresIntervention' THEN 1 END),
            COUNT_BIG(CASE WHEN [Status] = 'Succeeded' AND [OrderOutcome] = 'Pending' THEN 1 END),
            COALESCE(DATEDIFF_BIG(millisecond, MIN(CASE WHEN [Status] IN ('Processing', 'Unresolved', 'RefundPending') THEN [StepStartedAt] END), TODATETIMEOFFSET(SYSUTCDATETIME(), 0)), 0),
            COALESCE(DATEDIFF_BIG(millisecond, MIN(CASE WHEN [Status] = 'Succeeded' AND [OrderOutcome] = 'Pending' THEN [StepStartedAt] END), TODATETIMEOFFSET(SYSUTCDATETIME(), 0)), 0)
        FROM [Payments]
        WHERE [Status] NOT IN ('Failed', 'Refunded') AND NOT ([Status] = 'Succeeded' AND [OrderOutcome] = 'Confirmed');
        """;

    public async Task<IReadOnlyList<Guid>> ClaimAsync(string owner, int batch, TimeSpan lease, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
        var connection = context.Database.GetDbConnection();
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = ClaimSql;
            command.Parameters.Add(new SqlParameter("@batch", batch));
            command.Parameters.Add(new SqlParameter("@owner", owner));
            command.Parameters.Add(new SqlParameter("@leaseMilliseconds", (int)lease.TotalMilliseconds));
            var claimed = new List<Guid>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add(reader.GetGuid(0));
            }

            return claimed;
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    public async Task<WorkerBacklog> CountAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
        var connection = context.Database.GetDbConnection();
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = BacklogSql;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return new WorkerBacklog(
                new PaymentBacklog(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4) / 1000d),
                reader.GetInt64(5) / 1000d);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}

/// <summary>What the worker last observed, for the gauges and <c>/health/payments</c>.</summary>
internal sealed class PaymentWorkerState(TimeProvider time)
{
    private readonly Lock _lock = new();
    private WorkerBacklog _backlog = new(new PaymentBacklog(0, 0, 0, 0, 0), 0);
    private DateTimeOffset? _lastCycleAt;
    private bool _failing;

    public WorkerBacklog Backlog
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

    public void Observed(WorkerBacklog backlog)
    {
        lock (_lock)
        {
            _backlog = backlog;
        }
    }
}

/// <summary>
/// The payment worker (ADR-034 section 7): on every instance, with no leader, it claims due payments in bounded batches
/// and runs their steps with bounded parallelism. On shutdown it claims no new batch and lets the steps in flight finish
/// (each is bounded by its provider call); a step cut off is resumed by any instance after its lease, by reconciling.
/// </summary>
internal sealed partial class PaymentWorker(
    PaymentClaimStore claims,
    IServiceScopeFactory scopes,
    IOptions<PaymentWorkerOptions> options,
    PaymentWorkerState state,
    TimeProvider time,
    ILogger<PaymentWorker> logger) : BackgroundService
{
    /// <summary>The lease owner of this instance's claims: unique per process.</summary>
    public string Owner { get; } = CreateOwner();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            LogDisabled(logger);
            return;
        }

        PaymentMetrics.ObserveBacklog(() => state.Backlog.Backlog);
        var nextBacklogAt = DateTimeOffset.MinValue;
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

                var due = await claims.ClaimAsync(Owner, settings.BatchSize, settings.LeaseDuration, stoppingToken);
                claimed = due.Count;

                // Not the stopping token: a step in flight finishes, bounded by its own provider call.
                await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = settings.MaxParallelism }, async (paymentId, _) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IPaymentStepRunner>().RunAsync(paymentId, Owner, CancellationToken.None);
                });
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

            if (claimed < settings.BatchSize)
            {
                try
                {
                    await Task.Delay(settings.PollInterval * (0.8 + (0.4 * Random.Shared.NextDouble())), time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private static string CreateOwner()
    {
        var owner = $"worker:{Environment.MachineName}:{Guid.NewGuid():N}";
        return owner.Length <= 100 ? owner : owner[^100..];
    }

    [LoggerMessage(EventId = 6040, Level = LogLevel.Warning, Message = "The payment worker is disabled (Payment:Worker:Enabled=false): due payments wait")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 6041, Level = LogLevel.Warning, Message = "A payment worker cycle failed on the database; it retries after the poll interval")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);
}

/// <summary>
/// <c>/health/payments</c> (PAYMENT_OPERATIONS.md section 3): <c>Degraded</c> when a payment requires intervention, when
/// a payment has had no definitive outcome for longer than <see cref="PaymentWorkerOptions.StaleAfter"/>, when a
/// succeeded payment has had no order outcome for longer than <see cref="PaymentWorkerOptions.OutcomeStaleAfter"/>, or
/// when the worker is failing or not running. Never part of readiness.
/// </summary>
internal sealed class PaymentsHealthCheck(PaymentWorkerState state, IOptions<PaymentWorkerOptions> options, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var (lastCycle, failing) = state.Status;
        var (backlog, oldestAwaitingOutcome) = state.Backlog;
        var silentFor = lastCycle is { } at ? time.GetUtcNow() - at : (TimeSpan?)null;
        var problem =
            !settings.Enabled ? "The payment worker is disabled."
            : failing ? "The payment worker's last cycle failed."
            : silentFor is null || silentFor > settings.PollInterval + settings.LeaseDuration ? "The payment worker has not completed a cycle recently."
            : backlog.RequiresIntervention > 0 ? "A payment requires intervention."
            : backlog.OldestUnresolvedAgeSeconds > settings.StaleAfter.TotalSeconds ? "A payment has had no definitive outcome for too long."
            : oldestAwaitingOutcome > settings.OutcomeStaleAfter.TotalSeconds ? "A succeeded payment has had no order outcome for too long."
            : null;
        return Task.FromResult(problem is null ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded(problem));
    }
}

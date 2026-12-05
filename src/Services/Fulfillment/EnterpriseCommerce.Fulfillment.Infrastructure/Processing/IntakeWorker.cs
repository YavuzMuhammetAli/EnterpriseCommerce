using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Intakes;
using EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.Processing;

/// <summary>The intake worker's settings (ADR-038 section 3). Configuration section <c>Fulfillment:Intake</c>.</summary>
internal sealed class IntakeWorkerOptions
{
    public const string SectionName = "Fulfillment:Intake";

    public bool Enabled { get; set; } = true;

    /// <summary>The pause between claims while no intake is due (with ±20 % jitter). 100 ms to 1 minute.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Intakes claimed at once. 1 to 200.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>How long a claim holds an intake; a crashed holder's intakes are claimable after it. 10 seconds to 10 minutes.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Intakes processed in parallel per instance. 1 to 32.</summary>
    public int MaxParallelism { get; set; } = 4;

    /// <summary>The age of the oldest intake awaiting its snapshot after which <c>/health/intake</c> is degraded. 1 minute to 7 days.</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(10);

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

        if (StaleAfter < TimeSpan.FromMinutes(1) || StaleAfter > TimeSpan.FromDays(7))
        {
            yield return $"{SectionName}:StaleAfter must be 1 minute to 7 days.";
        }

        if (BacklogInterval < TimeSpan.FromSeconds(1) || BacklogInterval > TimeSpan.FromMinutes(10))
        {
            yield return $"{SectionName}:BacklogInterval must be 1 second to 10 minutes.";
        }
    }
}

/// <summary>
/// Claims due intakes on SQL Server's clock (ADR-038 section 3), the technique of Order's saga worker and Payment's
/// worker: every instance may claim, <c>READPAST</c> skips rows another claim or write holds, and the claim sets a lease.
/// An intake is due when it awaits its snapshot, its next attempt is due and its lease is free or expired.
/// </summary>
internal sealed class IntakeClaimStore(IServiceScopeFactory scopes)
{
    // UPDATE ... TOP (n) with the hints on the table it reads: a CTE gives the TOP an ORDER BY (oldest due first).
    private const string ClaimSql = """
        SET LOCK_TIMEOUT 5000;
        WITH due AS (
            SELECT TOP (@batch) [OrderId]
            FROM [OrderIntakes] WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE [State] = 'AwaitingSnapshot'
              AND [NextAttemptAt] <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
              AND ([LeaseUntil] IS NULL OR [LeaseUntil] < TODATETIMEOFFSET(SYSUTCDATETIME(), 0))
            ORDER BY [NextAttemptAt])
        UPDATE [i]
        SET [LeaseUntil] = DATEADD(millisecond, @leaseMilliseconds, TODATETIMEOFFSET(SYSUTCDATETIME(), 0))
        OUTPUT inserted.[OrderId], inserted.[TenantId], inserted.[ConfirmedEventId], inserted.[CorrelationId], inserted.[Attempts]
        FROM [OrderIntakes] AS [i] INNER JOIN due ON [i].[OrderId] = due.[OrderId];
        """;

    private const string BacklogSql = """
        SELECT
            COUNT_BIG(*),
            COALESCE(DATEDIFF_BIG(millisecond, MIN([CreatedAt]), TODATETIMEOFFSET(SYSUTCDATETIME(), 0)), 0)
        FROM [OrderIntakes]
        WHERE [State] = 'AwaitingSnapshot';
        """;

    public async Task<IReadOnlyList<ClaimedIntake>> ClaimAsync(int batch, TimeSpan lease, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
        var connection = context.Database.GetDbConnection();
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = ClaimSql;
            command.Parameters.Add(new SqlParameter("@batch", batch));
            command.Parameters.Add(new SqlParameter("@leaseMilliseconds", (int)lease.TotalMilliseconds));
            var claimed = new List<ClaimedIntake>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // A confirmed intake always has its event; only a tombstone (never awaiting) has none.
                claimed.Add(new ClaimedIntake(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetGuid(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt32(4)));
            }

            return claimed;
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    public async Task<IntakeBacklog> CountAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
        var connection = context.Database.GetDbConnection();
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = BacklogSql;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return new IntakeBacklog(reader.GetInt64(0), reader.GetInt64(1) / 1000d);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}

/// <summary>What the worker last observed, for the gauges and <c>/health/intake</c>.</summary>
internal sealed class IntakeWorkerState(TimeProvider time)
{
    private readonly Lock _lock = new();
    private IntakeBacklog _backlog = new(0, 0);
    private DateTimeOffset? _lastCycleAt;
    private bool _failing;

    public IntakeBacklog Backlog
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

    public void Observed(IntakeBacklog backlog)
    {
        lock (_lock)
        {
            _backlog = backlog;
        }
    }
}

/// <summary>
/// One worker cycle: claims due intakes and processes each (ADR-038 section 3). The snapshot call happens inside
/// <see cref="IntakeProcessor"/>, outside any transaction; its decision is one short write that re-locks the intake, so a
/// result for an intake that is no longer awaiting (closed, fulfilled by another holder after a lost lease, requeued) is
/// discarded. A failure on one intake never stops the others: its lease expires and any instance retries it.
/// </summary>
internal sealed partial class IntakeRunner(
    IntakeClaimStore claims,
    IServiceScopeFactory scopes,
    IOptions<IntakeWorkerOptions> options,
    ILogger<IntakeRunner> logger)
{
    /// <summary>Claims and processes one batch. Returns how many intakes were claimed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var due = await claims.ClaimAsync(settings.BatchSize, settings.LeaseDuration, cancellationToken);

        // Not the stopping token: an intake in flight finishes, bounded by the snapshot call's own timeout.
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = settings.MaxParallelism }, async (intake, _) =>
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IntakeProcessor>().ProcessAsync(intake, CancellationToken.None);
            }
            catch (Exception exception) when (exception is DataStoreUnavailableException or FulfillmentWriteConflictException || SqlServerErrors.IsSqlServerFailure(exception))
            {
                FulfillmentMetrics.RecordIntakeAttempt("error");
                LogIntakeFailed(logger, intake.OrderId, exception.GetType().Name);
            }
        });
        return due.Count;
    }

    [LoggerMessage(EventId = 8052, Level = LogLevel.Warning, Message = "Processing the intake of order {OrderId} failed on the database ({ExceptionType}); its lease expires and the intake is retried")]
    private static partial void LogIntakeFailed(ILogger logger, Guid orderId, string exceptionType);
}

/// <summary>
/// The intake worker (ADR-038 section 3): on every instance, with no leader, it claims due intakes in bounded batches and
/// processes them with bounded parallelism. On shutdown it claims no new batch and lets the intakes in flight finish.
/// </summary>
internal sealed partial class IntakeWorker(
    IntakeRunner runner,
    IntakeClaimStore claims,
    IOptions<IntakeWorkerOptions> options,
    IntakeWorkerState state,
    TimeProvider time,
    ILogger<IntakeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            LogDisabled(logger);
            return;
        }

        FulfillmentMetrics.ObserveBacklog(() => state.Backlog);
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

    [LoggerMessage(EventId = 8050, Level = LogLevel.Warning, Message = "The intake worker is disabled (Fulfillment:Intake:Enabled=false): awaiting intakes wait")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 8051, Level = LogLevel.Warning, Message = "An intake worker cycle failed on the database; it retries after the poll interval")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);
}

/// <summary>
/// <c>/health/intake</c> (FULFILLMENT_OPERATIONS.md section 3): <c>Degraded</c> when the oldest intake awaiting its snapshot
/// is older than <see cref="IntakeWorkerOptions.StaleAfter"/>, or when the worker is disabled, failing or not running.
/// Never part of readiness: an Order outage must not take the service out of rotation.
/// </summary>
internal sealed class IntakeHealthCheck(IntakeWorkerState state, IOptions<IntakeWorkerOptions> options, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var (lastCycle, failing) = state.Status;
        var silentFor = lastCycle is { } at ? time.GetUtcNow() - at : (TimeSpan?)null;
        var problem =
            !settings.Enabled ? "The intake worker is disabled."
            : failing ? "The intake worker's last cycle failed."
            : silentFor is null || silentFor > settings.PollInterval + settings.LeaseDuration ? "The intake worker has not completed a cycle recently."
            : state.Backlog.OldestPendingAgeSeconds > settings.StaleAfter.TotalSeconds ? "An intake has awaited its snapshot for too long."
            : null;
        return Task.FromResult(problem is null ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded(problem));
    }
}

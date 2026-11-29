using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Order.Infrastructure.Checkout;

/// <summary>The saga worker's settings (ADR-031 section 7). Configuration section <c>Order:Saga</c>.</summary>
internal sealed class CheckoutWorkerOptions
{
    public const string SectionName = "Order:Saga";

    public bool Enabled { get; set; } = true;

    /// <summary>The pause between claims while no saga is due (with ±20 % jitter). 100 ms to 1 minute.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Sagas claimed at once. 1 to 200.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>How long a claim holds a saga; a crashed holder's sagas are claimable after it. 10 seconds to 10 minutes.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Sagas run in parallel per instance. 1 to 32.</summary>
    public int MaxParallelism { get; set; } = 4;

    /// <summary>The age of a remote step after which <c>/health/checkout</c> is degraded. 1 minute to 24 hours.</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(15);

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

        if (StaleAfter < TimeSpan.FromMinutes(1) || StaleAfter > TimeSpan.FromHours(24))
        {
            yield return $"{SectionName}:StaleAfter must be 1 minute to 24 hours.";
        }

        if (BacklogInterval < TimeSpan.FromSeconds(1) || BacklogInterval > TimeSpan.FromMinutes(10))
        {
            yield return $"{SectionName}:BacklogInterval must be 1 second to 10 minutes.";
        }
    }
}

/// <summary>
/// Claims due sagas on SQL Server's clock (ADR-031 section 7), the technique of Inventory's expiry worker: every
/// instance may claim, <c>READPAST</c> skips rows another claim or write holds, and a claim sets a lease that the step
/// runner checks before it writes. A saga is due when its main step or its cart completion is due, and its lease is
/// free or expired.
/// </summary>
internal sealed class SagaClaimStore(IServiceScopeFactory scopes)
{
    private const string ClaimSql = """
        SET LOCK_TIMEOUT 5000;
        WITH due AS (
            SELECT TOP (@batch) [OrderId]
            FROM [CheckoutSagas] WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE [DueAt] IS NOT NULL
              AND [DueAt] <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
              AND ([LeaseExpiresAt] IS NULL OR [LeaseExpiresAt] < TODATETIMEOFFSET(SYSUTCDATETIME(), 0))
            ORDER BY [DueAt])
        UPDATE [s]
        SET [LeaseOwner] = @owner, [LeaseExpiresAt] = DATEADD(millisecond, @leaseMilliseconds, TODATETIMEOFFSET(SYSUTCDATETIME(), 0))
        OUTPUT inserted.[OrderId]
        FROM [CheckoutSagas] AS [s] INNER JOIN due ON [s].[OrderId] = due.[OrderId];
        """;

    private const string BacklogSql = """
        SELECT
            COUNT_BIG(CASE WHEN [State] IN ('ReservingStock', 'ResolvingUnconfirmedReservation', 'RequestingPayment', 'CommittingReservation', 'ReleasingReservation') THEN 1 END),
            COUNT_BIG(CASE WHEN [State] = 'Stuck' THEN 1 END),
            COALESCE(DATEDIFF_BIG(millisecond, MIN(CASE WHEN [State] IN ('ReservingStock', 'ResolvingUnconfirmedReservation', 'RequestingPayment', 'CommittingReservation', 'ReleasingReservation') THEN [StepStartedAt] END), TODATETIMEOFFSET(SYSUTCDATETIME(), 0)), 0)
        FROM [CheckoutSagas]
        WHERE [CompletedAt] IS NULL;
        """;

    public async Task<IReadOnlyList<Guid>> ClaimAsync(string owner, int batch, TimeSpan lease, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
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

    public async Task<SagaBacklog> CountAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
        var connection = context.Database.GetDbConnection();
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = BacklogSql;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return new SagaBacklog(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2) / 1000d);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}

/// <summary>What the worker last observed, for the gauges and <c>/health/checkout</c>.</summary>
internal sealed class CheckoutWorkerState(TimeProvider time)
{
    private readonly Lock _lock = new();
    private SagaBacklog _backlog = new(0, 0, 0);
    private DateTimeOffset? _lastCycleAt;
    private DateTimeOffset? _lastBacklogAt;
    private bool _failing;

    public SagaBacklog Backlog
    {
        get
        {
            lock (_lock)
            {
                return _backlog;
            }
        }
    }

    public (DateTimeOffset? LastCycleAt, DateTimeOffset? LastBacklogAt, bool Failing) Status
    {
        get
        {
            lock (_lock)
            {
                return (_lastCycleAt, _lastBacklogAt, _failing);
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

    public void Observed(SagaBacklog backlog)
    {
        lock (_lock)
        {
            _backlog = backlog;
            _lastBacklogAt = time.GetUtcNow();
        }
    }
}

/// <summary>
/// The saga worker (ADR-031 section 7): on every instance, with no leader, it claims due sagas in bounded batches and
/// runs their steps with bounded parallelism. On shutdown it claims no new batch and lets the steps in flight finish
/// (each is bounded by its call timeouts); a step cut off is resumed by any instance after its lease.
/// </summary>
internal sealed partial class CheckoutSagaWorker(
    SagaClaimStore claims,
    IServiceScopeFactory scopes,
    IOptions<CheckoutWorkerOptions> options,
    CheckoutWorkerState state,
    TimeProvider time,
    ILogger<CheckoutSagaWorker> logger) : BackgroundService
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

        OrderMetrics.ObserveBacklog(() => state.Backlog);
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

                // Not the stopping token: a step in flight finishes, bounded by its own call timeouts.
                await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = settings.MaxParallelism }, async (orderId, _) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<ICheckoutStepRunner>().RunAsync(orderId, Owner, CancellationToken.None);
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

    [LoggerMessage(EventId = 5150, Level = LogLevel.Warning, Message = "The checkout saga worker is disabled (Order:Saga:Enabled=false): due sagas wait")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 5151, Level = LogLevel.Warning, Message = "A checkout saga worker cycle failed on the database; it retries after the poll interval")]
    private static partial void LogCycleFailed(ILogger logger, Exception exception);
}

/// <summary>
/// <c>/health/checkout</c> (ORDER_OPERATIONS.md section 3): <c>Degraded</c> when a saga is stuck, when a remote step has
/// been in progress longer than <see cref="CheckoutWorkerOptions.StaleAfter"/>, or when the worker is failing or not
/// running. Never part of readiness: checkout and reads work without the worker.
/// </summary>
internal sealed class CheckoutHealthCheck(CheckoutWorkerState state, IOptions<CheckoutWorkerOptions> options, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var (lastCycle, _, failing) = state.Status;
        var backlog = state.Backlog;
        var silentFor = lastCycle is { } at ? time.GetUtcNow() - at : (TimeSpan?)null;
        var problem =
            !settings.Enabled ? "The saga worker is disabled."
            : failing ? "The saga worker's last cycle failed."
            : silentFor is null || silentFor > settings.PollInterval + settings.LeaseDuration ? "The saga worker has not completed a cycle recently."
            : backlog.Stuck > 0 ? "A checkout saga is stuck."
            : backlog.OldestActiveAgeSeconds > settings.StaleAfter.TotalSeconds ? "A checkout step has been in progress for too long."
            : null;
        return Task.FromResult(problem is null ? HealthCheckResult.Healthy() : HealthCheckResult.Degraded(problem));
    }
}

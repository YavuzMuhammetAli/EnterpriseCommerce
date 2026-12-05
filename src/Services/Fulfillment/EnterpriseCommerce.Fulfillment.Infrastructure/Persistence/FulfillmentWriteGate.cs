using System.Data;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Intakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;

/// <summary>
/// SQL Server implementation of <see cref="IFulfillmentWriteGate"/> (ADR-037 section 8). Each attempt gets a fresh scope
/// and context, and one <c>READ COMMITTED</c> transaction with <c>SET LOCK_TIMEOUT 5000</c>. The first statement reads the
/// database time used for every decision.
/// </summary>
/// <remarks>
/// The session's locking reads take update locks held to the end of the transaction, so two writers of one fulfillment are
/// serialized while readers continue, and a writer's outbox rows are inserted after its lock. A deadlock is retried as a
/// whole. A lock that cannot be obtained in time fails the operation with <see cref="DataStoreUnavailableException"/>.
/// </remarks>
internal sealed partial class FulfillmentWriteGate(IServiceScopeFactory scopes, ILogger<FulfillmentWriteGate> logger) : IFulfillmentWriteGate
{
    public const int MaxAttempts = 3;

    private const string SetLockTimeout = "SET LOCK_TIMEOUT 5000";

    private static readonly TimeSpan BaseBackoff = TimeSpan.FromMilliseconds(25);

    public async Task<TResult> ExecuteAsync<TResult>(
        string operation,
        Func<IFulfillmentWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(work);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await RunOnceAsync(work, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && SqlServerErrors.IsDeadlock(exception) && attempt < MaxAttempts)
            {
                LogDeadlockRetried(logger, operation, attempt);
                await Task.Delay(BaseBackoff * Math.Pow(2, attempt - 1) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 25)), cancellationToken);
            }
            catch (DbUpdateConcurrencyException exception)
            {
                throw new FulfillmentWriteConflictException("A concurrent change won.", exception);
            }
            catch (DbUpdateException exception) when (SqlServerErrors.IsUniqueViolation(exception))
            {
                throw new FulfillmentWriteConflictException("A unique rule refused the change.", exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && SqlServerErrors.IsSqlServerFailure(exception))
            {
                if (SqlServerErrors.IsDeadlock(exception))
                {
                    LogDeadlockExhausted(logger, operation, attempt);
                }

                throw new DataStoreUnavailableException($"The Fulfillment database could not complete '{operation}'.", exception);
            }
        }
    }

    private async Task<TResult> RunOnceAsync<TResult>(
        Func<IFulfillmentWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();

        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(SetLockTimeout, cancellationToken);
        var session = new FulfillmentWriteSession(context, await FulfillmentWriteSession.DatabaseNowAsync(context, cancellationToken));
        var decision = await work(session, cancellationToken);
        if (decision.ShouldCommit)
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        else
        {
            await transaction.RollbackAsync(cancellationToken);
        }

        return decision.Result;
    }

    [LoggerMessage(EventId = 8030, Level = LogLevel.Warning, Message = "Fulfillment write {Operation} was a deadlock victim on attempt {Attempt}; retrying the whole transaction")]
    private static partial void LogDeadlockRetried(ILogger logger, string operation, int attempt);

    [LoggerMessage(EventId = 8031, Level = LogLevel.Error, Message = "Fulfillment write {Operation} failed: deadlock retries exhausted after {Attempt} attempts")]
    private static partial void LogDeadlockExhausted(ILogger logger, string operation, int attempt);
}

/// <summary>The locking reads and staged changes of one write transaction (also used by the inbox handlers).</summary>
internal sealed class FulfillmentWriteSession(FulfillmentDbContext context, DateTimeOffset now) : IFulfillmentWriteSession
{
    public DateTimeOffset Now { get; } = now;

    public static async Task<DateTimeOffset> DatabaseNowAsync(FulfillmentDbContext context, CancellationToken cancellationToken) =>
        (await context.Database
            .SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0) AS [Value]")
            .ToListAsync(cancellationToken)).Single();

    public void UseMessageMetadata(MessageMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        context.UseMessageMetadata(metadata);
    }

    public Task<FulfillmentAggregate?> LockFulfillmentAsync(Guid tenantId, Guid fulfillmentId, CancellationToken cancellationToken) =>
        WithDetails(context.Fulfillments.FromSql($"SELECT * FROM [Fulfillments] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [Id] = {fulfillmentId} AND [TenantId] = {tenantId}"))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<FulfillmentAggregate?> LockFulfillmentByOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        // HOLDLOCK locks the key range of UX_Fulfillments_OrderId even when no row exists.
        WithDetails(context.Fulfillments.FromSql($"SELECT * FROM [Fulfillments] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [OrderId] = {orderId}"))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<OrderIntake?> LockIntakeAsync(Guid orderId, CancellationToken cancellationToken) =>
        // HOLDLOCK locks the order's key even when no intake exists, so a closure and a confirmation of one order are serialized.
        context.OrderIntakes.FromSql($"SELECT * FROM [OrderIntakes] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [OrderId] = {orderId}")
            .SingleOrDefaultAsync(cancellationToken);

    public void Add(FulfillmentAggregate fulfillment) => context.Fulfillments.Add(fulfillment);

    public void Add(OrderIntake intake) => context.OrderIntakes.Add(intake);

    private static IQueryable<FulfillmentAggregate> WithDetails(IQueryable<FulfillmentAggregate> fulfillments) =>
        fulfillments
            .Include(fulfillment => fulfillment.Lines)
            .Include(fulfillment => fulfillment.Shipment)
            .Include(fulfillment => fulfillment.Transitions)
            .AsSplitQuery();
}

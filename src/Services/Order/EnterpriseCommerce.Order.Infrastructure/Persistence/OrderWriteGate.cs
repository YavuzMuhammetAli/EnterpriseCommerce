using System.Data;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Order.Infrastructure.Persistence;

/// <summary>
/// SQL Server implementation of <see cref="IOrderWriteGate"/> (ADR-031 section 7). Each attempt gets a fresh scope and
/// context, and one <c>READ COMMITTED</c> transaction with <c>SET LOCK_TIMEOUT 5000</c>. The first statement reads the
/// database time used for every decision.
/// </summary>
/// <remarks>
/// The session's locking read takes update locks held to the end of the transaction, the order row before its saga
/// row, so two writers of one order are serialized while readers continue, and a writer's outbox rows are inserted
/// after its locks (ADR-033 section 2). A deadlock is still possible with another statement and is retried as a whole.
/// A lock that cannot be obtained in time fails the operation with <see cref="DataStoreUnavailableException"/>.
/// </remarks>
internal sealed partial class OrderWriteGate(IServiceScopeFactory scopes, ILogger<OrderWriteGate> logger) : IOrderWriteGate
{
    public const int MaxAttempts = 3;

    private const string SetLockTimeout = "SET LOCK_TIMEOUT 5000";

    private static readonly TimeSpan BaseBackoff = TimeSpan.FromMilliseconds(25);

    public async Task<TResult> ExecuteAsync<TResult>(
        string operation,
        Func<IOrderWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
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
                throw new OrderWriteConflictException(OrderWriteConflict.Other, "A concurrent change won.", exception);
            }
            catch (DbUpdateException exception) when (SqlServerErrors.IsUniqueViolation(exception))
            {
                var conflict = SqlServerErrors.ViolatesIndex(exception, OrderDbContext.IdempotencyIndex) ? OrderWriteConflict.IdempotencyKey
                    : SqlServerErrors.ViolatesIndex(exception, OrderDbContext.CartClaimIndex) ? OrderWriteConflict.CartClaim
                    : OrderWriteConflict.Other;
                throw new OrderWriteConflictException(conflict, "A unique rule refused the change.", exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && SqlServerErrors.IsSqlServerFailure(exception))
            {
                if (SqlServerErrors.IsDeadlock(exception))
                {
                    LogDeadlockExhausted(logger, operation, attempt);
                }

                throw new DataStoreUnavailableException($"The Order database could not complete '{operation}'.", exception);
            }
        }
    }

    private async Task<TResult> RunOnceAsync<TResult>(
        Func<IOrderWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrderDbContext>();

        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(SetLockTimeout, cancellationToken);
        var now = (await context.Database
            .SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0) AS [Value]")
            .ToListAsync(cancellationToken)).Single();

        var session = new OrderWriteSession(context, now);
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

    [LoggerMessage(
        EventId = 5020,
        Level = LogLevel.Warning,
        Message = "Order write {Operation} was a deadlock victim on attempt {Attempt}; retrying the whole transaction")]
    private static partial void LogDeadlockRetried(ILogger logger, string operation, int attempt);

    [LoggerMessage(
        EventId = 5021,
        Level = LogLevel.Error,
        Message = "Order write {Operation} failed: deadlock retries exhausted after {Attempt} attempts")]
    private static partial void LogDeadlockExhausted(ILogger logger, string operation, int attempt);
}

/// <summary>The locking reads and staged changes of one write transaction.</summary>
internal sealed class OrderWriteSession(OrderDbContext context, DateTimeOffset now) : IOrderWriteSession
{
    public DateTimeOffset Now { get; } = now;

    public void UseMessageMetadata(MessageMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        context.UseMessageMetadata(metadata);
    }

    public async Task<string> NextOrderNumberAsync(CancellationToken cancellationToken)
    {
        var value = (await context.Database
            .SqlQuery<long>($"SELECT NEXT VALUE FOR [OrderNumbers] AS [Value]")
            .ToListAsync(cancellationToken)).Single();
        return OrderNumbers.Format(value);
    }

    public Task<CustomerOrder?> FindByIdempotencyKeyAsync(string customerSubject, string idempotencyKey, CancellationToken cancellationToken) =>
        WithDetails(context.Orders)
            .Where(order => order.CustomerSubject == customerSubject && order.IdempotencyKey == idempotencyKey)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<Guid?> FindCartClaimAsync(string customerSubject, Guid cartId, int cartVersion, CancellationToken cancellationToken) =>
        await context.Orders.AsNoTracking()
            .Where(order => order.CustomerSubject == customerSubject && order.CartId == cartId && order.CartVersion == cartVersion && order.CartClaimActive)
            .Select(order => (Guid?)order.Id)
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<LockedOrder?> LockAsync(Guid orderId, CancellationToken cancellationToken)
    {
        // The lock order of every write path: the order row, then its saga row (ADR-031 section 7).
        var order = await context.Orders
            .FromSql($"SELECT * FROM [Orders] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {orderId}")
            .Include(o => o.Lines)
            .Include(o => o.History)
            .Include(o => o.Reservation).ThenInclude(r => r.Lines)
            .Include(o => o.Payment)
            .AsSplitQuery()
            .SingleOrDefaultAsync(cancellationToken);
        if (order is null)
        {
            return null;
        }

        var saga = await context.CheckoutSagas
            .FromSql($"SELECT * FROM [CheckoutSagas] WITH (UPDLOCK, ROWLOCK) WHERE [OrderId] = {orderId}")
            .SingleAsync(cancellationToken);
        return new LockedOrder(order, saga);
    }

    public void Add(CustomerOrder order, CheckoutSaga saga)
    {
        context.Orders.Add(order);
        context.CheckoutSagas.Add(saga);
    }

    private static IQueryable<CustomerOrder> WithDetails(IQueryable<CustomerOrder> orders) =>
        orders
            .Include(o => o.Lines)
            .Include(o => o.History)
            .Include(o => o.Reservation).ThenInclude(r => r.Lines)
            .Include(o => o.Payment)
            .AsSplitQuery();
}

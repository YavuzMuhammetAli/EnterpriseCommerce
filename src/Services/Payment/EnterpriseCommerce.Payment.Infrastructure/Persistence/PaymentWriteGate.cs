using System.Data;
using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Domain.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Payment.Infrastructure.Persistence;

/// <summary>
/// SQL Server implementation of <see cref="IPaymentWriteGate"/> (ADR-034 section 6). Each attempt gets a fresh scope and
/// context, and one <c>READ COMMITTED</c> transaction with <c>SET LOCK_TIMEOUT 5000</c>. The first statement reads the
/// database time used for every decision.
/// </summary>
/// <remarks>
/// The session's locking reads take update locks held to the end of the transaction, so two writers of one payment are
/// serialized while readers continue, and a writer's outbox rows are inserted after its lock (ADR-036 section 2). A
/// deadlock is retried as a whole. A lock that cannot be obtained in time fails the operation with
/// <see cref="DataStoreUnavailableException"/>.
/// </remarks>
internal sealed partial class PaymentWriteGate(IServiceScopeFactory scopes, ILogger<PaymentWriteGate> logger) : IPaymentWriteGate
{
    public const int MaxAttempts = 3;

    private const string SetLockTimeout = "SET LOCK_TIMEOUT 5000";

    private static readonly TimeSpan BaseBackoff = TimeSpan.FromMilliseconds(25);

    public async Task<TResult> ExecuteAsync<TResult>(
        string operation,
        Func<IPaymentWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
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
                throw new PaymentWriteConflictException(PaymentWriteConflict.Other, "A concurrent change won.", exception);
            }
            catch (DbUpdateException exception) when (SqlServerErrors.IsUniqueViolation(exception))
            {
                var conflict = SqlServerErrors.ViolatesIndex(exception, PaymentDbContext.IdempotencyIndex) ? PaymentWriteConflict.IdempotencyKey
                    : SqlServerErrors.ViolatesIndex(exception, PaymentDbContext.OrderIndex) ? PaymentWriteConflict.Order
                    : PaymentWriteConflict.Other;
                throw new PaymentWriteConflictException(conflict, "A unique rule refused the change.", exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && SqlServerErrors.IsSqlServerFailure(exception))
            {
                if (SqlServerErrors.IsDeadlock(exception))
                {
                    LogDeadlockExhausted(logger, operation, attempt);
                }

                throw new DataStoreUnavailableException($"The Payment database could not complete '{operation}'.", exception);
            }
        }
    }

    private async Task<TResult> RunOnceAsync<TResult>(
        Func<IPaymentWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();

        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(SetLockTimeout, cancellationToken);
        var session = new PaymentWriteSession(context, await PaymentWriteSession.DatabaseNowAsync(context, cancellationToken));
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

    [LoggerMessage(EventId = 6010, Level = LogLevel.Warning, Message = "Payment write {Operation} was a deadlock victim on attempt {Attempt}; retrying the whole transaction")]
    private static partial void LogDeadlockRetried(ILogger logger, string operation, int attempt);

    [LoggerMessage(EventId = 6011, Level = LogLevel.Error, Message = "Payment write {Operation} failed: deadlock retries exhausted after {Attempt} attempts")]
    private static partial void LogDeadlockExhausted(ILogger logger, string operation, int attempt);
}

/// <summary>The locking reads and staged changes of one write transaction (also used by the inbox handlers).</summary>
internal sealed class PaymentWriteSession(PaymentDbContext context, DateTimeOffset now) : IPaymentWriteSession
{
    public DateTimeOffset Now { get; } = now;

    public static async Task<DateTimeOffset> DatabaseNowAsync(PaymentDbContext context, CancellationToken cancellationToken) =>
        (await context.Database
            .SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0) AS [Value]")
            .ToListAsync(cancellationToken)).Single();

    public void UseMessageMetadata(MessageMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        context.UseMessageMetadata(metadata);
    }

    public Task<OrderPayment?> FindByIdempotencyKeyAsync(string clientId, string idempotencyKey, CancellationToken cancellationToken) =>
        WithDetails(context.Payments)
            .Where(payment => payment.ClientId == clientId && payment.IdempotencyKey == idempotencyKey)
            .SingleOrDefaultAsync(cancellationToken);

    public Task<OrderPayment?> LockByOrderAsync(Guid orderId, CancellationToken cancellationToken) =>
        // HOLDLOCK locks the key range of UX_Payments_OrderId even when no row exists, so no other transaction can insert
        // the order's payment until this one ends (ADR-034 section 6).
        WithDetails(context.Payments.FromSql($"SELECT * FROM [Payments] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [OrderId] = {orderId}"))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<bool> IsOrderClosedAsync(Guid orderId, CancellationToken cancellationToken) =>
        (await context.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM [OrderClosures] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [OrderId] = {orderId}")
            .ToListAsync(cancellationToken)).Single() > 0;

    public Task<OrderPayment?> LockAsync(Guid paymentId, CancellationToken cancellationToken) =>
        WithDetails(context.Payments.FromSql($"SELECT * FROM [Payments] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {paymentId}"))
            .SingleOrDefaultAsync(cancellationToken);

    public void Add(OrderPayment payment) => context.Payments.Add(payment);

    public void AddClosure(OrderClosure closure) => context.OrderClosures.Add(closure);

    private static IQueryable<OrderPayment> WithDetails(IQueryable<OrderPayment> payments) =>
        payments
            .Include(payment => payment.Operations)
            .Include(payment => payment.History)
            .AsSplitQuery();
}

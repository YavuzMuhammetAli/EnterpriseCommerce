using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.Application.Common;

/// <summary>Whether a write's staged changes are committed, and what the operation returns.</summary>
public readonly record struct WriteDecision<TResult>(bool ShouldCommit, TResult Result);

public static class WriteDecision
{
    public static WriteDecision<TResult> Commit<TResult>(TResult result) => new(true, result);

    public static WriteDecision<TResult> Rollback<TResult>(TResult result) => new(false, result);
}

/// <summary>Which unique rule of the database refused a write.</summary>
public enum OrderWriteConflict
{
    /// <summary>The customer's idempotency key is taken: a concurrent request with the same key won.</summary>
    IdempotencyKey,

    /// <summary>The cart version is already claimed by another active order of the customer.</summary>
    CartClaim,

    /// <summary>Another unique rule, or a concurrency token: a backstop the row locks prevent.</summary>
    Other,
}

/// <summary>A write was refused by a database constraint; nothing was committed.</summary>
public sealed class OrderWriteConflictException(OrderWriteConflict conflict, string message, Exception innerException)
    : Exception(message, innerException)
{
    public OrderWriteConflict Conflict { get; } = conflict;
}

/// <summary>An order and its saga, locked together in a write transaction.</summary>
public sealed record LockedOrder(CustomerOrder Order, CheckoutSaga Saga);

/// <summary>
/// Runs one Order write as one short transaction (ADR-031 section 7): <c>READ COMMITTED</c>, bounded lock waits, and a
/// whole-transaction retry when SQL Server picks it as a deadlock victim. No remote call happens inside: the work only
/// reads, locks and decides through the session, and returns whether to commit.
/// </summary>
/// <remarks>
/// The work may run more than once (a deadlock retry), so it must not have effects outside the session. A lock wait
/// beyond the timeout, an unreachable database or exhausted retries throw <see cref="DataStoreUnavailableException"/>;
/// a refused unique rule throws <see cref="OrderWriteConflictException"/>.
/// </remarks>
public interface IOrderWriteGate
{
    /// <param name="operation">A stable operation name, for logs.</param>
    /// <param name="work">The decision, run inside the transaction.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task<TResult> ExecuteAsync<TResult>(
        string operation,
        Func<IOrderWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
        CancellationToken cancellationToken);
}

/// <summary>
/// The reads and staged changes of one write transaction. The locking reads take update locks held until the
/// transaction ends, always the order row before its saga row: the lock order of every write path.
/// </summary>
public interface IOrderWriteSession
{
    /// <summary>The database time (<c>SYSUTCDATETIME()</c>) read when the transaction began: the clock of every decision.</summary>
    DateTimeOffset Now { get; }

    /// <summary>The correlation and causation IDs of the integration events this transaction writes. Required before a save with events.</summary>
    void UseMessageMetadata(MessageMetadata metadata);

    /// <summary>The next order number from the database sequence.</summary>
    Task<string> NextOrderNumberAsync(CancellationToken cancellationToken);

    /// <summary>The customer's order created with the key, or <c>null</c>.</summary>
    Task<CustomerOrder?> FindByIdempotencyKeyAsync(string customerSubject, string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>The customer's active order that claims the cart version, or <c>null</c>.</summary>
    Task<Guid?> FindCartClaimAsync(string customerSubject, Guid cartId, int cartVersion, CancellationToken cancellationToken);

    /// <summary>Locks and loads an order with its lines and reservation, then its saga; <c>null</c> when it does not exist.</summary>
    Task<LockedOrder?> LockAsync(Guid orderId, CancellationToken cancellationToken);

    void Add(CustomerOrder order, CheckoutSaga saga);
}

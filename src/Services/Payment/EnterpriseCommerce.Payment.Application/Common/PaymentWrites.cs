using EnterpriseCommerce.Payment.Domain.Payments;

namespace EnterpriseCommerce.Payment.Application.Common;

/// <summary>Whether a write's staged changes are committed, and what the operation returns.</summary>
public readonly record struct WriteDecision<TResult>(bool ShouldCommit, TResult Result);

public static class WriteDecision
{
    public static WriteDecision<TResult> Commit<TResult>(TResult result) => new(true, result);

    public static WriteDecision<TResult> Rollback<TResult>(TResult result) => new(false, result);
}

/// <summary>Which unique rule of the database refused a write.</summary>
public enum PaymentWriteConflict
{
    /// <summary>The client's idempotency key is taken: a concurrent request with the same key won.</summary>
    IdempotencyKey,

    /// <summary>The order already has a payment: a concurrent request for the same order won.</summary>
    Order,

    /// <summary>Another unique rule, or a concurrency token: a backstop the row locks prevent.</summary>
    Other,
}

/// <summary>A write was refused by a database constraint; nothing was committed.</summary>
public sealed class PaymentWriteConflictException(PaymentWriteConflict conflict, string message, Exception innerException)
    : Exception(message, innerException)
{
    public PaymentWriteConflict Conflict { get; } = conflict;
}

/// <summary>
/// Runs one Payment write as one short transaction (ADR-034 section 6): <c>READ COMMITTED</c>, bounded lock waits, and
/// a whole-transaction retry when SQL Server picks it as a deadlock victim. No provider call happens inside: the work
/// only reads, locks and decides through the session, and returns whether to commit.
/// </summary>
/// <remarks>
/// The work may run more than once (a deadlock retry), so it must not have effects outside the session. A lock wait
/// beyond the timeout, an unreachable database or exhausted retries throw <see cref="DataStoreUnavailableException"/>;
/// a refused unique rule throws <see cref="PaymentWriteConflictException"/>.
/// </remarks>
public interface IPaymentWriteGate
{
    Task<TResult> ExecuteAsync<TResult>(
        string operation,
        Func<IPaymentWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
        CancellationToken cancellationToken);
}

/// <summary>
/// The reads and staged changes of one write transaction. The locking reads hold their locks until the transaction
/// ends. The create path and the closure path both lock the order's key range of <c>Payments</c> first, so a closure
/// and a create of one order are serialized and neither can miss the other (ADR-034 section 6).
/// </summary>
public interface IPaymentWriteSession
{
    /// <summary>The database time (<c>SYSUTCDATETIME()</c>) read when the transaction began: the clock of every decision.</summary>
    DateTimeOffset Now { get; }

    /// <summary>The correlation and causation IDs of the events and history records this transaction writes.</summary>
    void UseMessageMetadata(MessageMetadata metadata);

    /// <summary>The client's payment created with the key, or <c>null</c>. Not locked.</summary>
    Task<OrderPayment?> FindByIdempotencyKeyAsync(string clientId, string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>
    /// Locks the order's key range of <c>Payments</c> (<c>UPDLOCK, HOLDLOCK</c>), whether or not a payment exists, and
    /// loads its payment; <c>null</c> when it has none.
    /// </summary>
    Task<OrderPayment?> LockByOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Whether a closure of the order is recorded, locking its key range of <c>OrderClosures</c>.</summary>
    Task<bool> IsOrderClosedAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Locks and loads a payment with its operations; <c>null</c> when it does not exist.</summary>
    Task<OrderPayment?> LockAsync(Guid paymentId, CancellationToken cancellationToken);

    void Add(OrderPayment payment);

    void AddClosure(OrderClosure closure);
}

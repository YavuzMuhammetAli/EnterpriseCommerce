using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;
using EnterpriseCommerce.Fulfillment.Domain.Intakes;

namespace EnterpriseCommerce.Fulfillment.Application.Common;

/// <summary>Whether a write's staged changes are committed, and what the operation returns.</summary>
public readonly record struct WriteDecision<TResult>(bool ShouldCommit, TResult Result);

public static class WriteDecision
{
    public static WriteDecision<TResult> Commit<TResult>(TResult result) => new(true, result);

    public static WriteDecision<TResult> Rollback<TResult>(TResult result) => new(false, result);
}

/// <summary>A write was refused by a database constraint or a concurrency token; nothing was committed.</summary>
public sealed class FulfillmentWriteConflictException(string message, Exception innerException)
    : Exception(message, innerException)
{
}

/// <summary>
/// Runs one Fulfillment write as one short transaction (ADR-037 section 8): <c>READ COMMITTED</c>, bounded lock waits,
/// and a whole-transaction retry when SQL Server picks it as a deadlock victim. No outbound call happens inside.
/// </summary>
/// <remarks>
/// The work may run more than once (a deadlock retry), so it must not have effects outside the session. A lock wait
/// beyond the timeout, an unreachable database or exhausted retries throw <see cref="DataStoreUnavailableException"/>; a
/// refused unique rule or concurrency token throws <see cref="FulfillmentWriteConflictException"/>.
/// </remarks>
public interface IFulfillmentWriteGate
{
    Task<TResult> ExecuteAsync<TResult>(
        string operation,
        Func<IFulfillmentWriteSession, CancellationToken, Task<WriteDecision<TResult>>> work,
        CancellationToken cancellationToken);
}

/// <summary>
/// The reads and staged changes of one write transaction. The locking reads hold their locks until the transaction
/// ends. The intake is always locked before the fulfillment, in every path, so no two paths deadlock on the pair.
/// </summary>
public interface IFulfillmentWriteSession
{
    /// <summary>The database time (<c>SYSUTCDATETIME()</c>) read when the transaction began: the clock of every decision.</summary>
    DateTimeOffset Now { get; }

    /// <summary>The correlation and causation IDs of the events this transaction writes.</summary>
    void UseMessageMetadata(MessageMetadata metadata);

    /// <summary>Locks and loads a tenant's fulfillment with its lines, shipment and history; <c>null</c> when it does not exist in the tenant.</summary>
    Task<FulfillmentAggregate?> LockFulfillmentAsync(Guid tenantId, Guid fulfillmentId, CancellationToken cancellationToken);

    /// <summary>Locks and loads the fulfillment of an order, whatever its tenant (the caller compares tenants); <c>null</c> when none exists.</summary>
    Task<FulfillmentAggregate?> LockFulfillmentByOrderAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>Locks the order's key range of <c>OrderIntakes</c> (<c>UPDLOCK, HOLDLOCK</c>), whether or not an intake exists, and loads it.</summary>
    Task<OrderIntake?> LockIntakeAsync(Guid orderId, CancellationToken cancellationToken);

    void Add(FulfillmentAggregate fulfillment);

    void Add(OrderIntake intake);
}

using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.Application.Orders;

public enum CancelStatus
{
    /// <summary>The order is cancelled now, or was already (<c>200</c>).</summary>
    Cancelled,

    /// <summary>No such order of the caller (<c>404</c>).</summary>
    NotFound,

    /// <summary>The order's status cannot be cancelled (<c>409 order-not-cancellable</c>).</summary>
    NotCancellable,
}

public sealed record CancelResult(CancelStatus Status, OrderView? Order = null, OrderStatus? CurrentStatus = null);

/// <summary>
/// The customer's cancellation (ADR-031 section 8): one transaction cancels an order that awaits payment and moves its
/// saga to the release; the worker releases the reservation as compensation right after.
/// </summary>
public sealed class CancelOrderHandler(IOrderWriteGate gate, IOrderQueries queries)
{
    public async Task<CancelResult> CancelAsync(string customerSubject, Guid orderId, string correlationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(customerSubject);
        ArgumentException.ThrowIfNullOrEmpty(correlationId);

        var (status, current) = await gate.ExecuteAsync("cancel", async (session, token) =>
        {
            // Another customer's order is not found, exactly like an unknown one.
            if (await session.LockAsync(orderId, token) is not { } locked || locked.Order.CustomerSubject != customerSubject)
            {
                return WriteDecision.Rollback<(CancelStatus, OrderStatus?)>((CancelStatus.NotFound, null));
            }

            session.UseMessageMetadata(MessageMetadata.ForRequest(correlationId)!);
            return locked.Saga.Cancel(locked.Order, session.Now) switch
            {
                CancelOutcome.Cancelled => WriteDecision.Commit<(CancelStatus, OrderStatus?)>((CancelStatus.Cancelled, OrderStatus.Cancelled)),
                CancelOutcome.AlreadyCancelled => WriteDecision.Rollback<(CancelStatus, OrderStatus?)>((CancelStatus.Cancelled, OrderStatus.Cancelled)),
                _ => WriteDecision.Rollback<(CancelStatus, OrderStatus?)>((CancelStatus.NotCancellable, locked.Order.Status)),
            };
        }, cancellationToken);

        OrderMetrics.RecordCancellation(status switch
        {
            CancelStatus.Cancelled => "cancelled",
            CancelStatus.NotFound => "not_found",
            _ => "not_cancellable",
        });

        return status == CancelStatus.NotFound
            ? new CancelResult(status)
            : new CancelResult(status, await queries.GetAsync(customerSubject, orderId, cancellationToken), current);
    }
}

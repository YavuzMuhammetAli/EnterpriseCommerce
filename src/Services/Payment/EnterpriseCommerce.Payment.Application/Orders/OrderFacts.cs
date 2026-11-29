using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Domain.Payments;

namespace EnterpriseCommerce.Payment.Application.Orders;

/// <summary>
/// The effects of Order's facts on payments (ADR-035 sections 6 and 7, ADR-036 section 5), applied inside the transaction
/// of the fact's processed-event record. Each returns a bounded label of its effect for the metrics. Every effect is
/// scoped to the event's tenant: another tenant's order is a recorded no-op.
/// </summary>
public static class OrderFacts
{
    /// <summary>
    /// <c>OrderCancelled</c> or <c>OrderExpired</c>: the order closed. The order's <c>Payments</c> range is locked first,
    /// the lock order of the create path, so a closure and a create of one order never both miss each other.
    /// </summary>
    public static async Task<string> ApplyClosureAsync(
        IPaymentWriteSession session,
        Guid tenantId,
        Guid orderId,
        string eventType,
        string reason,
        Guid eventId,
        PaymentPolicy policy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(policy);
        if (await session.LockByOrderAsync(orderId, cancellationToken) is not { } payment)
        {
            // No payment yet: record the closure, so that a create arriving later is refused (409 order-closed).
            if (await session.IsOrderClosedAsync(orderId, cancellationToken))
            {
                return Recorded(eventType, "already_closed");
            }

            session.AddClosure(OrderClosure.Record(orderId, tenantId, eventType, reason, eventId, session.Now));
            return Recorded(eventType, "closure_recorded");
        }

        if (payment.TenantId != tenantId)
        {
            return Recorded(eventType, "other_tenant");
        }

        var before = payment.Status;
        if (!payment.RecordOrderClosed(session.Now, policy))
        {
            return Recorded(eventType, "no_op");
        }

        return Recorded(eventType, (before, payment.Status) switch
        {
            (_, PaymentStatus.Failed) when before != PaymentStatus.Failed => "charge_stopped",
            (_, PaymentStatus.RefundPending) when before != PaymentStatus.RefundPending => "refund_started",
            _ => "closure_recorded",
        });
    }

    /// <summary><c>OrderConfirmed</c> with the event's payment: the order's outcome is recorded.</summary>
    public static async Task<string> ApplyConfirmationAsync(
        IPaymentWriteSession session,
        Guid tenantId,
        Guid orderId,
        Guid paymentId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (await session.LockByOrderAsync(orderId, cancellationToken) is not { } payment)
        {
            return Recorded("OrderConfirmed", "unknown_payment");
        }

        if (payment.TenantId != tenantId)
        {
            return Recorded("OrderConfirmed", "other_tenant");
        }

        if (payment.Id != paymentId)
        {
            return Recorded("OrderConfirmed", "payment_mismatch");
        }

        return Recorded("OrderConfirmed", payment.RecordOrderConfirmed(session.Now) ? "confirmed" : "no_op");
    }

    private static string Recorded(string fact, string effect)
    {
        PaymentMetrics.RecordOrderFact(fact, effect);
        return effect;
    }
}

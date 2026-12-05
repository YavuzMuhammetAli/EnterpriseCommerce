using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Intakes;

namespace EnterpriseCommerce.Fulfillment.Application.Intakes;

/// <summary>
/// The effects of Order's facts on intakes and fulfillments (ADR-038 sections 3 and 6), applied inside the transaction of
/// the fact's processed-event record. Each returns a bounded label of its effect, which is also recorded as a metric. The
/// intake is always locked first, then the fulfillment. Every effect is scoped to the event's tenant: another tenant's
/// order is a recorded no-op, which the caller logs at Warning.
/// </summary>
public static class OrderFacts
{
    /// <summary>The label of an effect scoped away by a tenant mismatch; the consumer logs it at Warning.</summary>
    public const string OtherTenant = "other_tenant";

    /// <summary><c>OrderConfirmed</c>: an awaiting intake is inserted unless one exists. A closed one is a tombstone and wins.</summary>
    public static async Task<string> ApplyConfirmedAsync(
        IFulfillmentWriteSession session,
        Guid tenantId,
        Guid orderId,
        string orderNumber,
        Guid eventId,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (await session.LockIntakeAsync(orderId, cancellationToken) is not { } intake)
        {
            session.Add(OrderIntake.Await(orderId, tenantId, orderNumber, eventId, correlationId, session.Now));
            return Recorded("OrderConfirmed", "intake_created");
        }

        if (!intake.BelongsTo(tenantId))
        {
            return Recorded("OrderConfirmed", OtherTenant);
        }

        return Recorded("OrderConfirmed", intake.State == IntakeState.Closed ? "already_closed" : "no_op");
    }

    /// <summary>
    /// <c>OrderCancelled</c> or <c>OrderExpired</c>. No intake: a tombstone is written. An awaiting intake is closed (a
    /// worker holding a lease discards its snapshot). A fulfilled one applies the closure rules of ADR-037 section 6.
    /// </summary>
    public static async Task<string> ApplyClosureAsync(
        IFulfillmentWriteSession session,
        Guid tenantId,
        Guid orderId,
        string eventType,
        Guid eventId,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        if (await session.LockIntakeAsync(orderId, cancellationToken) is not { } intake)
        {
            session.Add(OrderIntake.Tombstone(orderId, tenantId, session.Now));
            return Recorded(eventType, "tombstone_written");
        }

        if (!intake.BelongsTo(tenantId))
        {
            return Recorded(eventType, OtherTenant);
        }

        switch (intake.State)
        {
            case IntakeState.AwaitingSnapshot:
            case IntakeState.Rejected:
                intake.Close(session.Now);
                return Recorded(eventType, "intake_closed");

            case IntakeState.Fulfilled:
                if (await session.LockFulfillmentByOrderAsync(orderId, cancellationToken) is not { } fulfillment || fulfillment.TenantId != tenantId)
                {
                    // A fulfilled intake without its fulfillment, or one of another tenant, cannot happen: record it, change nothing.
                    return Recorded(eventType, "fulfillment_missing");
                }

                session.UseMessageMetadata(new MessageMetadata(correlationId ?? eventId.ToString(), eventId.ToString()));
                return Recorded(eventType, fulfillment.ApplyClosure(eventType, correlationId, session.Now) switch
                {
                    ClosureEffect.Cancelled => "cancelled",
                    ClosureEffect.InterventionFlagged => "intervention_flagged",
                    _ => "no_op",
                });

            default:
                return Recorded(eventType, "no_op");
        }
    }

    private static string Recorded(string fact, string effect)
    {
        FulfillmentMetrics.RecordClosure(fact, effect);
        return effect;
    }
}

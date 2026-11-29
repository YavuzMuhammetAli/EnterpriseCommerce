namespace EnterpriseCommerce.Payment.Domain.Payments;

/// <summary>
/// A closure of an order that Payment learned before the order had a payment (ADR-034 section 6, ADR-036 section 5): a
/// later create for the order is refused, so a charge is never started for a closed order.
/// </summary>
public sealed class OrderClosure
{
    public const int MaxReasonLength = 32;

    private OrderClosure(Guid orderId, Guid tenantId, string eventType, string reason, Guid eventId, DateTimeOffset closedAt)
    {
        OrderId = orderId;
        TenantId = tenantId;
        EventType = eventType;
        Reason = reason;
        EventId = eventId;
        ClosedAt = closedAt;
    }

    /// <summary>For the persistence layer only.</summary>
    private OrderClosure()
    {
        EventType = string.Empty;
        Reason = string.Empty;
    }

    public Guid OrderId { get; private set; }

    public Guid TenantId { get; private set; }

    /// <summary><c>OrderCancelled</c> or <c>OrderExpired</c>.</summary>
    public string EventType { get; private set; }

    /// <summary>The event's raw reason (an open set), kept for operators.</summary>
    public string Reason { get; private set; }

    /// <summary>The event that recorded the closure.</summary>
    public Guid EventId { get; private set; }

    public DateTimeOffset ClosedAt { get; private set; }

    public static OrderClosure Record(Guid orderId, Guid tenantId, string eventType, string reason, Guid eventId, DateTimeOffset closedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (orderId == Guid.Empty || tenantId == Guid.Empty || eventId == Guid.Empty)
        {
            throw new ArgumentException("A closure needs its order, tenant and event.");
        }

        return new OrderClosure(orderId, tenantId, eventType, reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength], eventId, closedAt);
    }
}

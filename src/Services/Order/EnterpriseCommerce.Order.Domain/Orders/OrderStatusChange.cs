namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>One entry of an order's append-only status history.</summary>
public sealed class OrderStatusChange
{
    private OrderStatusChange(Guid orderId, int orderVersion, OrderStatus status, string? reason, DateTimeOffset at)
    {
        OrderId = orderId;
        OrderVersion = orderVersion;
        Status = status;
        Reason = reason;
        At = at;
    }

    /// <summary>For the persistence layer only.</summary>
    private OrderStatusChange()
    {
    }

    public Guid OrderId { get; private set; }

    /// <summary>The order's version after the change: unique per order.</summary>
    public int OrderVersion { get; private set; }

    public OrderStatus Status { get; private set; }

    /// <summary>The failure or closing reason, or <c>null</c>.</summary>
    public string? Reason { get; private set; }

    public DateTimeOffset At { get; private set; }

    internal static OrderStatusChange Record(Guid orderId, int orderVersion, OrderStatus status, string? reason, DateTimeOffset at) =>
        new(orderId, orderVersion, status, reason, at);
}

namespace EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

/// <summary>
/// The status of a fulfillment (ADR-037 section 3). The names are stored and published as strings, so they are a
/// contract: <see cref="Delivered"/> and <see cref="Cancelled"/> are terminal.
/// </summary>
public enum FulfillmentStatus
{
    /// <summary>Created from a confirmed order, not yet worked.</summary>
    Pending,

    /// <summary>The merchant started preparing the order.</summary>
    Preparing,

    /// <summary>The order is packed; a shipment may be registered.</summary>
    Packed,

    /// <summary>The shipment was dispatched.</summary>
    Shipped,

    /// <summary>The merchant confirmed the delivery. Terminal.</summary>
    Delivered,

    /// <summary>Order closed the order before dispatch. Terminal.</summary>
    Cancelled,
}

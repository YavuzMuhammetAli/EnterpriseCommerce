using EnterpriseCommerce.Fulfillment.Domain.Common;

namespace EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

/// <summary>A fulfillment exists for a confirmed order: it is <see cref="FulfillmentStatus.Pending"/>.</summary>
public sealed record FulfillmentCreated(
    Guid FulfillmentId,
    Guid TenantId,
    Guid OrderId,
    string OrderNumber,
    int LineCount,
    int FulfillmentVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

/// <summary>The merchant dispatched the shipment. The shipment values are those at dispatch.</summary>
public sealed record ShipmentDispatched(
    Guid FulfillmentId,
    Guid TenantId,
    Guid OrderId,
    string OrderNumber,
    ShipmentProviderKind ProviderKind,
    string CarrierName,
    string? TrackingReference,
    int FulfillmentVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

/// <summary>The merchant confirmed the delivery (a claim, not a carrier's or customer's confirmation).</summary>
public sealed record FulfillmentDelivered(
    Guid FulfillmentId,
    Guid TenantId,
    Guid OrderId,
    string OrderNumber,
    int FulfillmentVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

/// <summary>Order closed the order before dispatch, so the fulfillment ended. <c>Reason</c> is the closing event's type.</summary>
public sealed record FulfillmentCancelled(
    Guid FulfillmentId,
    Guid TenantId,
    Guid OrderId,
    string OrderNumber,
    string Reason,
    int FulfillmentVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Common;
using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.Infrastructure.Messaging;

/// <summary>
/// The one explicit mapper from Order domain events to integration event contracts (ADR-023 section 5, ADR-033
/// section 1). It is the only messaging code that knows business types. Contracts: <c>docs/events/ORDER_EVENTS.md</c>.
/// </summary>
internal static class OrderIntegrationEvents
{
    /// <summary>The producer name in every envelope.</summary>
    public const string Producer = "order";

    public const string OrderAwaitingPaymentEventType = "OrderAwaitingPayment";
    public const string OrderCancelledEventType = "OrderCancelled";
    public const string OrderExpiredEventType = "OrderExpired";
    public const string OrderConfirmedEventType = "OrderConfirmed";

    /// <summary>
    /// The versions each public event is published in. One version normally; a breaking change lists the new version
    /// next to the old one for the dual-publication period (docs/events/README.md, "A breaking change").
    /// </summary>
    public static IReadOnlyList<int> Versions { get; } = [1];

    /// <summary>The outbox rows of one domain event: one per published version, sharing one event ID.</summary>
    /// <exception cref="InvalidOperationException">The event has no mapping, or breaks a contract rule.</exception>
    public static IReadOnlyList<OutboxMessage> ToOutboxMessages(IDomainEvent domainEvent, MessageMetadata metadata, string topic)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return IntegrationEventSerializer.ToOutboxMessages(ToFact(domainEvent), Producer, metadata.CorrelationId, metadata.CausationId, topic);
    }

    /// <summary>
    /// Maps a domain event to its fact. Every domain event of the service is public; a new one must be listed here, so
    /// that it is never silently left unpublished. The key is the merchant's tenant ID (ADR-033 section 1).
    /// </summary>
    public static IntegrationEventFact ToFact(IDomainEvent domainEvent) => domainEvent switch
    {
        OrderAwaitingPayment awaiting => Fact(OrderAwaitingPaymentEventType, awaiting.OrderId, awaiting.MerchantTenantId, awaiting.OccurredAt, new OrderAwaitingPaymentV1Payload(
            awaiting.OrderNumber,
            nameof(OrderStatus.AwaitingPayment),
            new OrderMoneyV1(awaiting.Total, awaiting.Currency),
            awaiting.LineCount,
            awaiting.PaymentDueAt,
            awaiting.OrderVersion)),
        OrderCancelled cancelled => Fact(OrderCancelledEventType, cancelled.OrderId, cancelled.MerchantTenantId, cancelled.OccurredAt, new OrderClosedV1Payload(
            cancelled.OrderNumber, nameof(OrderStatus.Cancelled), cancelled.Reason.ToString(), cancelled.OrderVersion)),
        OrderExpired expired => Fact(OrderExpiredEventType, expired.OrderId, expired.MerchantTenantId, expired.OccurredAt, new OrderClosedV1Payload(
            expired.OrderNumber, nameof(OrderStatus.Expired), expired.Reason.ToString(), expired.OrderVersion)),
        OrderConfirmed confirmed => Fact(OrderConfirmedEventType, confirmed.OrderId, confirmed.MerchantTenantId, confirmed.OccurredAt, new OrderConfirmedV1Payload(
            confirmed.OrderNumber,
            nameof(OrderStatus.Confirmed),
            new OrderMoneyV1(confirmed.Total, confirmed.Currency),
            confirmed.PaymentId,
            confirmed.OccurredAt,
            confirmed.OrderVersion)),
        null => throw new ArgumentNullException(nameof(domainEvent)),
        _ => throw new InvalidOperationException($"The domain event {domainEvent.GetType().Name} has no integration event mapping."),
    };

    private static IntegrationEventFact Fact(string eventType, Guid orderId, Guid tenantId, DateTimeOffset occurredAt, object payloadV1) =>
        new(Guid.CreateVersion7(occurredAt), eventType, orderId, tenantId, occurredAt, [.. Versions.Select(version => new IntegrationEventVersion(version, version switch
        {
            1 => payloadV1,
            _ => throw new InvalidOperationException($"{eventType} v{version} has no payload mapping."),
        }))]);
}

/// <summary>An exact amount and its currency, as published.</summary>
internal sealed record OrderMoneyV1(decimal Amount, string Currency);

/// <summary>
/// The payload of <c>OrderAwaitingPayment</c> v1 (<c>docs/events/schemas/order/OrderAwaitingPayment.v1.schema.json</c>).
/// The envelope's <c>aggregateId</c> is the order and its <c>tenantId</c> the merchant. <paramref name="Status"/> is an
/// open set.
/// </summary>
internal sealed record OrderAwaitingPaymentV1Payload(
    string OrderNumber,
    string Status,
    OrderMoneyV1 Total,
    int LineCount,
    DateTimeOffset PaymentDueAtUtc,
    long OrderVersion);

/// <summary>
/// The payload of <c>OrderCancelled</c> and <c>OrderExpired</c> v1 (<c>docs/events/schemas/order/Order{Cancelled,Expired}.v1.schema.json</c>):
/// one shape, two facts. <paramref name="Status"/> and <paramref name="Reason"/> are open sets.
/// </summary>
internal sealed record OrderClosedV1Payload(
    string OrderNumber,
    string Status,
    string Reason,
    long OrderVersion);

/// <summary>
/// The payload of <c>OrderConfirmed</c> v1 (<c>docs/events/schemas/order/OrderConfirmed.v1.schema.json</c>, ADR-036
/// section 3). <paramref name="Status"/> is an open set; <paramref name="PaymentId"/> is Payment's opaque identifier.
/// </summary>
internal sealed record OrderConfirmedV1Payload(
    string OrderNumber,
    string Status,
    OrderMoneyV1 Total,
    Guid PaymentId,
    DateTimeOffset ConfirmedAtUtc,
    long OrderVersion);

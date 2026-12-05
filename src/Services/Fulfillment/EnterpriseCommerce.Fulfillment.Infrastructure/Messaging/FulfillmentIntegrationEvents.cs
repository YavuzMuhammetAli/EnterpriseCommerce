using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Common;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.Messaging;

/// <summary>Fulfillment's use of the shared outbox and relay (ADR-039 section 1).</summary>
internal static class FulfillmentOutbox
{
    public const string OutboxSection = "Fulfillment:Outbox";
    public const string KafkaSection = "Fulfillment:Kafka";
    public const string DefaultTopic = "fulfillment.events";
    public const string MeterName = "EnterpriseCommerce.Fulfillment.Outbox";

    public static OutboxRelayProfile Profile { get; } = new()
    {
        OutboxSection = OutboxSection,
        KafkaSection = KafkaSection,
        DefaultTopic = DefaultTopic,
        KafkaClientId = "fulfillment-outbox-relay",
        LockApplicationName = "fulfillment-outbox-relay",
        MeterName = MeterName,
        SettingsReference = "FULFILLMENT_OPERATIONS.md section 2",
    };
}

/// <summary>
/// The one explicit mapper from Fulfillment domain events to integration event contracts (ADR-023 section 5, ADR-039
/// section 1). It is the only messaging code that knows business types. Contracts: <c>docs/events/FULFILLMENT_EVENTS.md</c>.
/// The envelope's <c>aggregateId</c> is the fulfillment, its key the merchant's tenant ID. No payload carries a price, a
/// customer subject, an actor, a note or an address.
/// </summary>
internal static class FulfillmentIntegrationEvents
{
    /// <summary>The producer name in every envelope.</summary>
    public const string Producer = "fulfillment";

    public const string FulfillmentCreatedEventType = "FulfillmentCreated";
    public const string ShipmentDispatchedEventType = "ShipmentDispatched";
    public const string FulfillmentDeliveredEventType = "FulfillmentDelivered";
    public const string FulfillmentCancelledEventType = "FulfillmentCancelled";

    /// <summary>The versions each public event is published in (docs/events/README.md, "A breaking change").</summary>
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
    /// that it is never silently left unpublished.
    /// </summary>
    public static IntegrationEventFact ToFact(IDomainEvent domainEvent) => domainEvent switch
    {
        FulfillmentCreated created => Fact(FulfillmentCreatedEventType, created.FulfillmentId, created.TenantId, created.OccurredAt, new FulfillmentCreatedV1Payload(
            created.OrderId, created.OrderNumber, nameof(FulfillmentStatus.Pending), created.FulfillmentVersion, created.LineCount)),
        ShipmentDispatched dispatched => Fact(ShipmentDispatchedEventType, dispatched.FulfillmentId, dispatched.TenantId, dispatched.OccurredAt, new ShipmentDispatchedV1Payload(
            dispatched.OrderId,
            dispatched.OrderNumber,
            nameof(FulfillmentStatus.Shipped),
            dispatched.FulfillmentVersion,
            dispatched.ProviderKind.ToString(),
            dispatched.CarrierName,
            dispatched.TrackingReference,
            dispatched.OccurredAt)),
        FulfillmentDelivered delivered => Fact(FulfillmentDeliveredEventType, delivered.FulfillmentId, delivered.TenantId, delivered.OccurredAt, new FulfillmentDeliveredV1Payload(
            delivered.OrderId, delivered.OrderNumber, nameof(FulfillmentStatus.Delivered), delivered.FulfillmentVersion, delivered.OccurredAt)),
        FulfillmentCancelled cancelled => Fact(FulfillmentCancelledEventType, cancelled.FulfillmentId, cancelled.TenantId, cancelled.OccurredAt, new FulfillmentCancelledV1Payload(
            cancelled.OrderId, cancelled.OrderNumber, nameof(FulfillmentStatus.Cancelled), cancelled.FulfillmentVersion, cancelled.Reason)),
        null => throw new ArgumentNullException(nameof(domainEvent)),
        _ => throw new InvalidOperationException($"The domain event {domainEvent.GetType().Name} has no integration event mapping."),
    };

    private static IntegrationEventFact Fact(string eventType, Guid fulfillmentId, Guid tenantId, DateTimeOffset occurredAt, object payloadV1) =>
        new(Guid.CreateVersion7(occurredAt), eventType, fulfillmentId, tenantId, occurredAt, [.. Versions.Select(version => new IntegrationEventVersion(version, version switch
        {
            1 => payloadV1,
            _ => throw new InvalidOperationException($"{eventType} v{version} has no payload mapping."),
        }))]);
}

/// <summary>The payload of <c>FulfillmentCreated</c> v1. <c>Status</c> is an open set.</summary>
internal sealed record FulfillmentCreatedV1Payload(Guid OrderId, string OrderNumber, string Status, long FulfillmentVersion, int LineCount);

/// <summary>The payload of <c>ShipmentDispatched</c> v1. <c>TrackingReference</c> is always present and may be <c>null</c>.</summary>
internal sealed record ShipmentDispatchedV1Payload(
    Guid OrderId,
    string OrderNumber,
    string Status,
    long FulfillmentVersion,
    string ProviderKind,
    string CarrierName,
    string? TrackingReference,
    DateTimeOffset DispatchedAtUtc);

/// <summary>The payload of <c>FulfillmentDelivered</c> v1: the merchant's claim.</summary>
internal sealed record FulfillmentDeliveredV1Payload(Guid OrderId, string OrderNumber, string Status, long FulfillmentVersion, DateTimeOffset DeliveredAtUtc);

/// <summary>The payload of <c>FulfillmentCancelled</c> v1. <c>Reason</c> is an open set (the closing Order event's type).</summary>
internal sealed record FulfillmentCancelledV1Payload(Guid OrderId, string OrderNumber, string Status, long FulfillmentVersion, string Reason);

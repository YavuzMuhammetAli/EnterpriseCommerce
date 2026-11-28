using EnterpriseCommerce.BuildingBlocks.Messaging;

namespace EnterpriseCommerce.Order.Infrastructure.Messaging;

/// <summary>Order's use of the shared outbox and relay (ADR-033 sections 1 and 3).</summary>
internal static class OrderOutbox
{
    public const string OutboxSection = "Order:Outbox";
    public const string KafkaSection = "Order:Kafka";
    public const string DefaultTopic = "order.events";
    public const string MeterName = "EnterpriseCommerce.Order.Outbox";

    public static OutboxRelayProfile Profile { get; } = new()
    {
        OutboxSection = OutboxSection,
        KafkaSection = KafkaSection,
        DefaultTopic = DefaultTopic,
        KafkaClientId = "order-outbox-relay",
        LockApplicationName = "order-outbox-relay",
        MeterName = MeterName,
        SettingsReference = "ORDER_OPERATIONS.md section 2",
    };
}

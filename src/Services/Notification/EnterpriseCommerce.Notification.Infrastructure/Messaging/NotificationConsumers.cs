using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

namespace EnterpriseCommerce.Notification.Infrastructure.Messaging;

/// <summary>
/// Notification's three inbox consumers, one per source topic (ADR-044 section 1, ADR-036 section 4). Every consumer reads
/// the broker connection of <see cref="KafkaSection" /> (bound by <see cref="DependencyInjection" />: Notification publishes
/// nothing, so no outbox relay binds it), and dead-letters to <c>&lt;group&gt;.dlt</c>.
/// </summary>
internal static class NotificationConsumers
{
    /// <summary>The broker connection of the consumers: <c>Notification:Kafka</c>.</summary>
    public const string KafkaSection = "Notification:Kafka";

    public const string SettingsReference = "ADR-044 section 1";

    public const string OrdersGroupId = "notification.orders";
    public const string PaymentsGroupId = "notification.payments";
    public const string FulfillmentsGroupId = "notification.fulfillments";

    public const string OrdersMeterName = "EnterpriseCommerce.Notification.OrderConsumer";
    public const string PaymentsMeterName = "EnterpriseCommerce.Notification.PaymentConsumer";
    public const string FulfillmentsMeterName = "EnterpriseCommerce.Notification.FulfillmentConsumer";

    /// <summary><c>order.events</c>: <c>OrderConfirmed</c> and <c>OrderExpired</c>.</summary>
    public static InboxConsumerProfile Orders { get; } = new()
    {
        ConsumerSection = "Notification:OrderConsumer",
        KafkaSection = KafkaSection,
        DefaultTopic = "order.events",
        DefaultGroupId = OrdersGroupId,
        KafkaClientId = "notification-order-consumer",
        MeterName = OrdersMeterName,
        SettingsReference = SettingsReference,
    };

    /// <summary><c>payment.events</c>: <c>PaymentFailed</c>.</summary>
    public static InboxConsumerProfile Payments { get; } = new()
    {
        ConsumerSection = "Notification:PaymentConsumer",
        KafkaSection = KafkaSection,
        DefaultTopic = "payment.events",
        DefaultGroupId = PaymentsGroupId,
        KafkaClientId = "notification-payment-consumer",
        MeterName = PaymentsMeterName,
        SettingsReference = SettingsReference,
    };

    /// <summary><c>fulfillment.events</c>: <c>ShipmentDispatched</c>, <c>FulfillmentDelivered</c> and <c>FulfillmentCancelled</c>.</summary>
    public static InboxConsumerProfile Fulfillments { get; } = new()
    {
        ConsumerSection = "Notification:FulfillmentConsumer",
        KafkaSection = KafkaSection,
        DefaultTopic = "fulfillment.events",
        DefaultGroupId = FulfillmentsGroupId,
        KafkaClientId = "notification-fulfillment-consumer",
        MeterName = FulfillmentsMeterName,
        SettingsReference = SettingsReference,
    };

    public static IReadOnlyList<InboxConsumerProfile> All { get; } = [Orders, Payments, Fulfillments];
}

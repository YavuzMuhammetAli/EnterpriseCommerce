using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Domain.Common;
using EnterpriseCommerce.Payment.Domain.Payments;

namespace EnterpriseCommerce.Payment.Infrastructure.Messaging;

/// <summary>Payment's use of the shared outbox and relay (ADR-036 section 1).</summary>
internal static class PaymentOutbox
{
    public const string OutboxSection = "Payment:Outbox";
    public const string KafkaSection = "Payment:Kafka";
    public const string DefaultTopic = "payment.events";
    public const string MeterName = "EnterpriseCommerce.Payment.Outbox";

    public static OutboxRelayProfile Profile { get; } = new()
    {
        OutboxSection = OutboxSection,
        KafkaSection = KafkaSection,
        DefaultTopic = DefaultTopic,
        KafkaClientId = "payment-outbox-relay",
        LockApplicationName = "payment-outbox-relay",
        MeterName = MeterName,
        SettingsReference = "PAYMENT_OPERATIONS.md section 2",
    };
}

/// <summary>
/// The one explicit mapper from Payment domain events to integration event contracts (ADR-023 section 5, ADR-036
/// section 1). It is the only messaging code that knows business types. Contracts: <c>docs/events/PAYMENT_EVENTS.md</c>.
/// </summary>
internal static class PaymentIntegrationEvents
{
    /// <summary>The producer name in every envelope.</summary>
    public const string Producer = "payment";

    public const string PaymentSucceededEventType = "PaymentSucceeded";
    public const string PaymentFailedEventType = "PaymentFailed";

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
    /// that it is never silently left unpublished. The key is the merchant's tenant ID (ADR-036 section 1).
    /// </summary>
    public static IntegrationEventFact ToFact(IDomainEvent domainEvent) => domainEvent switch
    {
        PaymentSucceeded succeeded => Fact(PaymentSucceededEventType, succeeded.PaymentId, succeeded.TenantId, succeeded.OccurredAt, new PaymentSucceededV1Payload(
            succeeded.OrderId,
            succeeded.OrderNumber,
            new PaymentMoneyV1(succeeded.Amount, succeeded.Currency),
            succeeded.OccurredAt,
            succeeded.PaymentVersion)),
        PaymentFailed failed => Fact(PaymentFailedEventType, failed.PaymentId, failed.TenantId, failed.OccurredAt, new PaymentFailedV1Payload(
            failed.OrderId,
            failed.OrderNumber,
            failed.Reason.ToString(),
            failed.PaymentVersion)),
        null => throw new ArgumentNullException(nameof(domainEvent)),
        _ => throw new InvalidOperationException($"The domain event {domainEvent.GetType().Name} has no integration event mapping."),
    };

    private static IntegrationEventFact Fact(string eventType, Guid paymentId, Guid tenantId, DateTimeOffset occurredAt, object payloadV1) =>
        new(Guid.CreateVersion7(occurredAt), eventType, paymentId, tenantId, occurredAt, [.. Versions.Select(version => new IntegrationEventVersion(version, version switch
        {
            1 => payloadV1,
            _ => throw new InvalidOperationException($"{eventType} v{version} has no payload mapping."),
        }))]);
}

/// <summary>An exact amount and its currency, as published.</summary>
internal sealed record PaymentMoneyV1(decimal Amount, string Currency);

/// <summary>
/// The payload of <c>PaymentSucceeded</c> v1 (<c>docs/events/schemas/payment/PaymentSucceeded.v1.schema.json</c>). The
/// envelope's <c>aggregateId</c> is the payment and its <c>tenantId</c> the merchant.
/// </summary>
internal sealed record PaymentSucceededV1Payload(
    Guid OrderId,
    string OrderNumber,
    PaymentMoneyV1 Amount,
    DateTimeOffset SucceededAtUtc,
    long PaymentVersion);

/// <summary>
/// The payload of <c>PaymentFailed</c> v1 (<c>docs/events/schemas/payment/PaymentFailed.v1.schema.json</c>).
/// <paramref name="Reason"/> is an open set.
/// </summary>
internal sealed record PaymentFailedV1Payload(
    Guid OrderId,
    string OrderNumber,
    string Reason,
    long PaymentVersion);

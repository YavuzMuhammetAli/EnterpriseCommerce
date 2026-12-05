using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Intakes;
using EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.Messaging;

/// <summary>Fulfillment's consumption of Order's events (ADR-039 section 4).</summary>
internal static class FulfillmentConsumer
{
    public const string ConsumerSection = "Fulfillment:Consumer";
    public const string GroupId = "fulfillment.orders";
    public const string MeterName = "EnterpriseCommerce.Fulfillment.Consumer";

    public static InboxConsumerProfile Profile { get; } = new()
    {
        ConsumerSection = ConsumerSection,
        KafkaSection = FulfillmentOutbox.KafkaSection,
        DefaultTopic = "order.events",
        DefaultGroupId = GroupId,
        KafkaClientId = "fulfillment-order-consumer",
        MeterName = MeterName,
        SettingsReference = "FULFILLMENT_OPERATIONS.md section 2",
    };
}

/// <summary>
/// The shared validation of Order's v1 payloads, by hand against the committed schemas under
/// <c>docs/events/schemas/order</c> (a test checks the two agree). The same shape as Payment's validation of the same
/// topic: both consumers read the same contract.
/// </summary>
internal static partial class OrderPayloads
{
    public static string? ValidateCommon(ReceivedEnvelope envelope, int version, out JsonElement payload)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        payload = envelope.Payload;
        if (version != 1)
        {
            return "payload-invalid:version";
        }

        if (envelope.TenantId is null)
        {
            return "envelope-invalid:tenantId-required";
        }

        if (!PayloadReader.TryString(payload, "orderNumber", out var orderNumber) || !OrderNumberPattern().IsMatch(orderNumber))
        {
            return "payload-invalid:orderNumber";
        }

        if (!PayloadReader.TryString(payload, "status", out var status) || !TokenPattern().IsMatch(status))
        {
            return "payload-invalid:status";
        }

        return PayloadReader.TryLong(payload, "orderVersion", 1, out _) ? null : "payload-invalid:orderVersion";
    }

    public static bool IsToken(string value) => TokenPattern().IsMatch(value);

    /// <summary>A money object: a number greater than 0 with at most 2 decimals, and a 3-letter currency.</summary>
    public static bool TryMoney(JsonElement payload, string name, out decimal amount, out string currency)
    {
        amount = 0;
        currency = string.Empty;
        return payload.TryGetProperty(name, out var money)
            && money.ValueKind == JsonValueKind.Object
            && money.TryGetProperty("amount", out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetDecimal(out amount)
            && amount > 0
            && decimal.Round(amount, 2) == amount
            && PayloadReader.TryString(money, "currency", out currency)
            && CurrencyPattern().IsMatch(currency);
    }

    [GeneratedRegex("^EC-[0-9]{10}$", RegexOptions.CultureInvariant)]
    private static partial Regex OrderNumberPattern();

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    [GeneratedRegex("^[A-Z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPattern();
}

/// <summary>
/// Applies Order's <c>OrderConfirmed</c> v1 (ADR-038 section 3) in the transaction of its processed-event record. The
/// event carries neither lines nor a customer subject, so its effect is an <b>intake</b>: the worker fetches the snapshot
/// later. The order is the envelope's <c>aggregateId</c>, scoped to its <c>tenantId</c>; another tenant's intake is a
/// recorded no-op, logged at Warning.
/// </summary>
internal sealed partial class OrderConfirmedHandler(ILogger<OrderConfirmedHandler> logger) : IIntegrationEventHandler<FulfillmentDbContext>
{
    public string Producer => "order";

    public string EventType => "OrderConfirmed";

    public IReadOnlySet<int> ImplementedVersions { get; } = new HashSet<int> { 1 };

    public int DefaultPreferredVersion => 1;

    public string? Validate(ReceivedEnvelope envelope, int version)
    {
        if (OrderPayloads.ValidateCommon(envelope, version, out var payload) is { } invalid)
        {
            return invalid;
        }

        if (!OrderPayloads.TryMoney(payload, "total", out _, out _))
        {
            return "payload-invalid:total";
        }

        if (!PayloadReader.TryGuid(payload, "paymentId", out _))
        {
            return "payload-invalid:paymentId";
        }

        return PayloadReader.TryUtcTimestamp(payload, "confirmedAtUtc", out _) ? null : "payload-invalid:confirmedAtUtc";
    }

    public async Task<string> ApplyAsync(FulfillmentDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(fact);
        var envelope = fact.Envelope;
        PayloadReader.TryString(envelope.Payload, "orderNumber", out var orderNumber);
        var session = new FulfillmentWriteSession(context, await FulfillmentWriteSession.DatabaseNowAsync(context, cancellationToken));
        var effect = await OrderFacts.ApplyConfirmedAsync(
            session, envelope.TenantId!.Value, envelope.AggregateId, orderNumber, envelope.EventId, envelope.CorrelationId, cancellationToken);
        if (effect == OrderFacts.OtherTenant)
        {
            LogOtherTenant(logger, envelope.EventId, EventType);
        }

        return effect;
    }

    [LoggerMessage(EventId = 8040, Level = LogLevel.Warning, Message = "{EventType} {IntegrationEventId} names an order whose intake belongs to another tenant: no effect")]
    private static partial void LogOtherTenant(ILogger logger, Guid integrationEventId, string eventType);
}

/// <summary>
/// Applies Order's <c>OrderCancelled</c> or <c>OrderExpired</c> v1 (ADR-038 section 6) in the transaction of its
/// processed-event record: a closure before the fulfillment exists closes the intake or writes the tombstone, and a
/// closure after it applies the closure rules of ADR-037 section 6. <c>status</c> and <c>reason</c> are open sets: the
/// event type states the closure. Both events are defensive today (ADR-038 section 5).
/// </summary>
internal abstract partial class OrderClosedHandler(ILogger logger) : IIntegrationEventHandler<FulfillmentDbContext>
{
    public string Producer => "order";

    public abstract string EventType { get; }

    public IReadOnlySet<int> ImplementedVersions { get; } = new HashSet<int> { 1 };

    public int DefaultPreferredVersion => 1;

    public string? Validate(ReceivedEnvelope envelope, int version)
    {
        if (OrderPayloads.ValidateCommon(envelope, version, out var payload) is { } invalid)
        {
            return invalid;
        }

        return PayloadReader.TryString(payload, "reason", out var reason) && OrderPayloads.IsToken(reason) ? null : "payload-invalid:reason";
    }

    public async Task<string> ApplyAsync(FulfillmentDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(fact);
        var envelope = fact.Envelope;
        var session = new FulfillmentWriteSession(context, await FulfillmentWriteSession.DatabaseNowAsync(context, cancellationToken));

        // OrderFacts sets the message metadata (the consumed message causes any event this writes) where it writes one.
        var effect = await OrderFacts.ApplyClosureAsync(session, envelope.TenantId!.Value, envelope.AggregateId, EventType, envelope.EventId, envelope.CorrelationId, cancellationToken);
        if (effect == OrderFacts.OtherTenant)
        {
            LogOtherTenant(logger, envelope.EventId, EventType);
        }
        else if (effect == "intervention_flagged")
        {
            LogInterventionRequired(logger, envelope.AggregateId, EventType);
        }

        return effect;
    }

    [LoggerMessage(EventId = 8041, Level = LogLevel.Warning, Message = "{EventType} {IntegrationEventId} names an order whose intake belongs to another tenant: no effect")]
    private static partial void LogOtherTenant(ILogger logger, Guid integrationEventId, string eventType);

    [LoggerMessage(EventId = 8042, Level = LogLevel.Warning, Message = "Order {OrderId} closed ({EventType}) after its goods were dispatched: the fulfillment needs intervention")]
    private static partial void LogInterventionRequired(ILogger logger, Guid orderId, string eventType);
}

internal sealed class OrderCancelledHandler(ILogger<OrderCancelledHandler> logger) : OrderClosedHandler(logger)
{
    public override string EventType => "OrderCancelled";
}

internal sealed class OrderExpiredHandler(ILogger<OrderExpiredHandler> logger) : OrderClosedHandler(logger)
{
    public override string EventType => "OrderExpired";
}

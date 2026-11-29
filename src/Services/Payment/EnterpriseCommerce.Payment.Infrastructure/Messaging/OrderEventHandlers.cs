using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Application.Orders;
using EnterpriseCommerce.Payment.Application.Payments;
using EnterpriseCommerce.Payment.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Payment.Infrastructure.Messaging;

/// <summary>Payment's consumption of Order's events (ADR-036 section 5).</summary>
internal static class PaymentConsumer
{
    public const string ConsumerSection = "Payment:Consumer";
    public const string GroupId = "payment.orders";
    public const string MeterName = "EnterpriseCommerce.Payment.Consumer";

    public static InboxConsumerProfile Profile { get; } = new()
    {
        ConsumerSection = ConsumerSection,
        KafkaSection = PaymentOutbox.KafkaSection,
        DefaultTopic = "order.events",
        DefaultGroupId = GroupId,
        KafkaClientId = "payment-order-consumer",
        MeterName = MeterName,
        SettingsReference = "PAYMENT_OPERATIONS.md section 2",
    };
}

/// <summary>
/// The shared validation of Order's v1 payloads, by hand against the committed schemas under
/// <c>docs/events/schemas/order</c> (a test checks the two agree).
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
/// Applies Order's <c>OrderCancelled</c> or <c>OrderExpired</c> v1 (ORDER_EVENTS.md, ADR-036 section 5) in the
/// transaction of its processed-event record: the order closed, so a charge that was never sent stops, and a success is
/// refunded. The order is the envelope's <c>aggregateId</c>, scoped to its <c>tenantId</c>. <c>status</c> and
/// <c>reason</c> are open sets: the event type states the closure.
/// </summary>
internal abstract partial class OrderClosedHandler(PaymentSettings settings, ILogger logger) : IIntegrationEventHandler<PaymentDbContext>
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

    public async Task<string> ApplyAsync(PaymentDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(fact);
        var envelope = fact.Envelope;
        PayloadReader.TryString(envelope.Payload, "reason", out var reason);
        var session = new PaymentWriteSession(context, await PaymentWriteSession.DatabaseNowAsync(context, cancellationToken));

        // The consumed message causes any event this writes (ADR-033 section 1).
        session.UseMessageMetadata(new MessageMetadata(envelope.CorrelationId, envelope.EventId.ToString("D")));
        var effect = await OrderFacts.ApplyClosureAsync(session, envelope.TenantId!.Value, envelope.AggregateId, EventType, reason, envelope.EventId, settings.Policy(), cancellationToken);
        if (effect == "other_tenant")
        {
            LogOtherTenant(logger, envelope.EventId, EventType);
        }
        else if (effect is "refund_started" or "charge_stopped")
        {
            LogCompensation(logger, envelope.AggregateId, EventType, effect);
        }

        return effect;
    }

    [LoggerMessage(EventId = 6060, Level = LogLevel.Warning, Message = "{EventType} {IntegrationEventId} names an order whose payment belongs to another tenant: no effect")]
    private static partial void LogOtherTenant(ILogger logger, Guid integrationEventId, string eventType);

    [LoggerMessage(EventId = 6061, Level = LogLevel.Information, Message = "Order {OrderId} closed ({EventType}): {Effect}")]
    private static partial void LogCompensation(ILogger logger, Guid orderId, string eventType, string effect);
}

internal sealed class OrderCancelledHandler(PaymentSettings settings, ILogger<OrderCancelledHandler> logger) : OrderClosedHandler(settings, logger)
{
    public override string EventType => "OrderCancelled";
}

internal sealed class OrderExpiredHandler(PaymentSettings settings, ILogger<OrderExpiredHandler> logger) : OrderClosedHandler(settings, logger)
{
    public override string EventType => "OrderExpired";
}

/// <summary>
/// Applies Order's <c>OrderConfirmed</c> v1 (ADR-036 section 3): the order was confirmed with the event's payment, so the
/// payment's order outcome is recorded. A mismatching payment, an unknown order or another tenant is a recorded no-op.
/// </summary>
internal sealed partial class OrderConfirmedHandler(ILogger<OrderConfirmedHandler> logger) : IIntegrationEventHandler<PaymentDbContext>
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

    public async Task<string> ApplyAsync(PaymentDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(fact);
        var envelope = fact.Envelope;
        PayloadReader.TryGuid(envelope.Payload, "paymentId", out var paymentId);
        var session = new PaymentWriteSession(context, await PaymentWriteSession.DatabaseNowAsync(context, cancellationToken));
        session.UseMessageMetadata(new MessageMetadata(envelope.CorrelationId, envelope.EventId.ToString("D")));
        var effect = await OrderFacts.ApplyConfirmationAsync(session, envelope.TenantId!.Value, envelope.AggregateId, paymentId, cancellationToken);
        if (effect is "other_tenant" or "payment_mismatch" or "unknown_payment")
        {
            LogNotApplied(logger, envelope.EventId, effect);
        }

        return effect;
    }

    [LoggerMessage(EventId = 6062, Level = LogLevel.Warning, Message = "OrderConfirmed {IntegrationEventId} does not match a payment ({Effect}): no effect")]
    private static partial void LogNotApplied(ILogger logger, Guid integrationEventId, string effect);
}

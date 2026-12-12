using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Notification.Application.Events;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Notification.Infrastructure.Messaging;

/// <summary>
/// The consumers' effects (ADR-044 sections 2 to 6): each validates its envelope and payload by hand against the committed
/// schemas under <c>docs/events/schemas</c> (a test checks the two agree), parses the fact and stages the notification rows on
/// the inbox's own <see cref="NotificationDbContext" />. It opens no transaction, saves nothing, and calls no HTTP and no
/// SMTP: the inbox commits the rows with the processed-event record, or none of them.
/// </summary>
/// <remarks>
/// The time of the stale-fact rule and of the rows is the database's (<c>SYSUTCDATETIME</c>), read inside the inbox's
/// transaction, so the instances never compare their own clocks. The correlation is the envelope's, and the causation of
/// each notification is the fact's own event ID (the stager). A value of an open set this version does not know produces no
/// email and no dead letter: a Warning with the event ID, the property and the value, and a metric (ADR-044 section 5).
/// </remarks>
internal abstract partial class NotificationFactHandler(NotificationStager stager, TimeProvider time, ILogger logger, string producer, string eventType, string meterName)
    : IIntegrationEventHandler<NotificationDbContext>
{
    public string Producer => producer;

    public string EventType => eventType;

    public IReadOnlySet<int> ImplementedVersions { get; } = new HashSet<int> { 1 };

    public int DefaultPreferredVersion => 1;

    public string? Validate(ReceivedEnvelope envelope, int version)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (version != 1)
        {
            return "payload-invalid:version";
        }

        if (envelope.TenantId is not { } tenantId || tenantId == Guid.Empty)
        {
            return "envelope-invalid:tenantId-required";
        }

        if (Parse(envelope) is not { } parsed)
        {
            return $"payload-invalid:{Reason(envelope)}";
        }

        // The stager's own checks (a tenant, an amount, a template value) are pure, so an invalid fact is found here and dead-lettered.
        var staged = stager.Stage(parsed.Fact, time.GetUtcNow());
        return staged.Kind == StagingKind.Invalid ? $"payload-invalid:{Sanitize(staged.Detail)}" : null;
    }

    public async Task<string> ApplyAsync(NotificationDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(fact);
        var envelope = fact.Envelope;
        var parsed = Parse(envelope) ?? throw new InvalidOperationException($"The {EventType} fact was accepted by validation and cannot be read.");

        if (parsed.UnknownProperty is { } property)
        {
            LogUnknownValue(logger, envelope.EventId, EventType, property.Name, property.Value);
            InboxConsumerMetrics.For(meterName).UnknownValues.Add(1, new KeyValuePair<string, object?>("property", property.Name));
            return "unknown_value";
        }

        var now = await SqlRunner.DatabaseNowAsync(context, cancellationToken);
        var recorder = new EventNotificationRecorder(stager, new NotificationStagingStore(context));
        var result = await recorder.RecordAsync(parsed.Fact, now, cancellationToken);

        switch (result.Kind)
        {
            case StagingKind.Staged:
                return result.Added == 0 ? "duplicate" : result.Added == 1 ? "staged" : "staged_many";

            case StagingKind.UnknownValue:
                LogUnknownValue(logger, envelope.EventId, EventType, result.Detail ?? "unknown", parsed.Fact is PaymentFailedFact failed ? failed.Reason ?? string.Empty : string.Empty);
                InboxConsumerMetrics.For(meterName).UnknownValues.Add(1, new KeyValuePair<string, object?>("property", result.Detail ?? "unknown"));
                return "unknown_value";

            case StagingKind.NotApplicable:
                return "not_applicable";

            default:
                // Validation found no invalid fact, so this cannot happen: fail the attempt rather than ignore a fact.
                throw new InvalidOperationException($"The {EventType} fact was staged as {result.Kind}.");
        }
    }

    /// <summary>The fact of a valid envelope, or <see langword="null" /> when a member is missing or of the wrong shape.</summary>
    protected abstract ParsedFact? Parse(ReceivedEnvelope envelope);

    /// <summary>The first invalid member, for the dead-letter reason. Bounded and free of values.</summary>
    protected abstract string Reason(ReceivedEnvelope envelope);

    protected static FactEnvelope FactEnvelopeOf(ReceivedEnvelope envelope) =>
        new(envelope.EventId, envelope.OccurredAtUtc, envelope.TenantId, envelope.CorrelationId);

    /// <summary>The reason of a dead letter: letters, digits and a few separators, bounded.</summary>
    private static string Sanitize(string? detail)
    {
        var chars = (detail ?? "unknown").Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':').Take(64).ToArray();
        return chars.Length == 0 ? "unknown" : new string(chars);
    }

    protected sealed record ParsedFact(NotificationFact Fact, (string Name, string Value)? UnknownProperty = null);

    [LoggerMessage(
        EventId = 10160,
        Level = LogLevel.Warning,
        Message = "{EventType} {IntegrationEventId} carries a value this version does not know ({Property} = {Value}): no notification is staged")]
    private static partial void LogUnknownValue(ILogger logger, Guid integrationEventId, string eventType, string property, string value);
}

/// <summary>The shared payload checks of the three producers' v1 schemas.</summary>
internal static partial class FactPayloads
{
    public static bool OrderNumber(JsonElement payload, out string orderNumber) =>
        PayloadReader.TryString(payload, "orderNumber", out orderNumber) && OrderNumberPattern().IsMatch(orderNumber);

    /// <summary>An open-set token: a capital letter and up to 31 letters and digits.</summary>
    public static bool Token(JsonElement payload, string name, out string value) =>
        PayloadReader.TryString(payload, name, out value) && TokenPattern().IsMatch(value);

    public static bool Version(JsonElement payload, string name) => PayloadReader.TryLong(payload, name, 1, out _);

    /// <summary>A money object: an amount greater than 0 with at most 2 decimals, and a 3-letter currency.</summary>
    public static bool Money(JsonElement payload, string name, out decimal amount, out string currency)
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

    /// <summary>A tracking reference: a string of the allowed shape, or <see langword="null" />. The member must be present.</summary>
    public static bool TrackingReference(JsonElement payload, out string? value)
    {
        value = null;
        if (!payload.TryGetProperty("trackingReference", out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.String || property.GetString() is not { } text || !TrackingPattern().IsMatch(text))
        {
            return false;
        }

        value = text;
        return true;
    }

    /// <summary>The carrier name: 1 to 100 characters.</summary>
    public static bool CarrierName(JsonElement payload, out string value) =>
        PayloadReader.TryString(payload, "carrierName", out value) && value.Length is >= 1 and <= 100;

    [GeneratedRegex("^EC-[0-9]{10}$", RegexOptions.CultureInvariant)]
    private static partial Regex OrderNumberPattern();

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    [GeneratedRegex("^[A-Z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPattern();

    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TrackingPattern();
}

/// <summary><c>OrderConfirmed</c> v1 (<c>order.events</c>): the customer's confirmation and the merchant's parent notification.</summary>
internal sealed class OrderConfirmedHandler(NotificationStager stager, TimeProvider time, ILogger<OrderConfirmedHandler> logger)
    : NotificationFactHandler(stager, time, logger, "order", "OrderConfirmed", NotificationConsumers.OrdersMeterName)
{
    protected override ParsedFact? Parse(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return FactPayloads.OrderNumber(payload, out var orderNumber)
            && FactPayloads.Token(payload, "status", out _)
            && FactPayloads.Money(payload, "total", out var amount, out var currency)
            && PayloadReader.TryGuid(payload, "paymentId", out _)
            && PayloadReader.TryUtcTimestamp(payload, "confirmedAtUtc", out _)
            && FactPayloads.Version(payload, "orderVersion")
                ? new ParsedFact(new OrderConfirmedFact(FactEnvelopeOf(envelope), envelope.AggregateId, orderNumber, amount, currency))
                : null;
    }

    protected override string Reason(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return !FactPayloads.OrderNumber(payload, out _) ? "orderNumber"
            : !FactPayloads.Token(payload, "status", out _) ? "status"
            : !FactPayloads.Money(payload, "total", out _, out _) ? "total"
            : !PayloadReader.TryGuid(payload, "paymentId", out _) ? "paymentId"
            : !PayloadReader.TryUtcTimestamp(payload, "confirmedAtUtc", out _) ? "confirmedAtUtc"
            : "orderVersion";
    }
}

/// <summary><c>OrderExpired</c> v1 (<c>order.events</c>): the customer's notice. <c>reason</c> is an open set and is not needed.</summary>
internal sealed class OrderExpiredHandler(NotificationStager stager, TimeProvider time, ILogger<OrderExpiredHandler> logger)
    : NotificationFactHandler(stager, time, logger, "order", "OrderExpired", NotificationConsumers.OrdersMeterName)
{
    protected override ParsedFact? Parse(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return FactPayloads.OrderNumber(payload, out var orderNumber)
            && FactPayloads.Token(payload, "status", out _)
            && FactPayloads.Token(payload, "reason", out _)
            && FactPayloads.Version(payload, "orderVersion")
                ? new ParsedFact(new OrderExpiredFact(FactEnvelopeOf(envelope), envelope.AggregateId, orderNumber))
                : null;
    }

    protected override string Reason(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return !FactPayloads.OrderNumber(payload, out _) ? "orderNumber"
            : !FactPayloads.Token(payload, "status", out _) ? "status"
            : !FactPayloads.Token(payload, "reason", out _) ? "reason"
            : "orderVersion";
    }
}

/// <summary>
/// <c>PaymentFailed</c> v1 (<c>payment.events</c>): a decline notice only for the reason <c>Declined</c>. The order is the
/// payload's <c>orderId</c> (the aggregate is the payment). <c>PaymentWindowElapsed</c> and <c>OrderClosed</c> stage nothing
/// (<c>OrderExpired</c> covers them), and an unknown reason fails closed.
/// </summary>
internal sealed class PaymentFailedHandler(NotificationStager stager, TimeProvider time, ILogger<PaymentFailedHandler> logger)
    : NotificationFactHandler(stager, time, logger, "payment", "PaymentFailed", NotificationConsumers.PaymentsMeterName)
{
    protected override ParsedFact? Parse(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return PayloadReader.TryGuid(payload, "orderId", out var orderId)
            && FactPayloads.OrderNumber(payload, out var orderNumber)
            && FactPayloads.Token(payload, "reason", out var reason)
            && FactPayloads.Version(payload, "paymentVersion")
                ? new ParsedFact(new PaymentFailedFact(FactEnvelopeOf(envelope), orderId, orderNumber, reason))
                : null;
    }

    protected override string Reason(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return !PayloadReader.TryGuid(payload, "orderId", out _) ? "orderId"
            : !FactPayloads.OrderNumber(payload, out _) ? "orderNumber"
            : !FactPayloads.Token(payload, "reason", out _) ? "reason"
            : "paymentVersion";
    }
}

/// <summary>
/// <c>ShipmentDispatched</c> v1 (<c>fulfillment.events</c>). The carrier and the tracking reference are the merchant's
/// entries, a reference and not proof of delivery; the reference may be null. <c>providerKind</c> is an open set: only
/// <c>Manual</c> is known, and another value produces no email (fail closed).
/// </summary>
internal sealed class ShipmentDispatchedHandler(NotificationStager stager, TimeProvider time, ILogger<ShipmentDispatchedHandler> logger)
    : NotificationFactHandler(stager, time, logger, "fulfillment", "ShipmentDispatched", NotificationConsumers.FulfillmentsMeterName)
{
    /// <summary>The only provider kind this version knows.</summary>
    public const string ManualProviderKind = "Manual";

    protected override ParsedFact? Parse(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        if (!(PayloadReader.TryGuid(payload, "orderId", out var orderId)
            && FactPayloads.OrderNumber(payload, out var orderNumber)
            && FactPayloads.Token(payload, "status", out _)
            && FactPayloads.Version(payload, "fulfillmentVersion")
            && FactPayloads.Token(payload, "providerKind", out var providerKind)
            && FactPayloads.CarrierName(payload, out var carrier)
            && FactPayloads.TrackingReference(payload, out var tracking)
            && PayloadReader.TryUtcTimestamp(payload, "dispatchedAtUtc", out _)))
        {
            return null;
        }

        var fact = new ShipmentDispatchedFact(FactEnvelopeOf(envelope), orderId, orderNumber, carrier, tracking);
        return string.Equals(providerKind, ManualProviderKind, StringComparison.Ordinal)
            ? new ParsedFact(fact)
            : new ParsedFact(fact, ("providerKind", providerKind));
    }

    protected override string Reason(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return !PayloadReader.TryGuid(payload, "orderId", out _) ? "orderId"
            : !FactPayloads.OrderNumber(payload, out _) ? "orderNumber"
            : !FactPayloads.Token(payload, "status", out _) ? "status"
            : !FactPayloads.Version(payload, "fulfillmentVersion") ? "fulfillmentVersion"
            : !FactPayloads.Token(payload, "providerKind", out _) ? "providerKind"
            : !FactPayloads.CarrierName(payload, out _) ? "carrierName"
            : !FactPayloads.TrackingReference(payload, out _) ? "trackingReference"
            : "dispatchedAtUtc";
    }
}

/// <summary><c>FulfillmentDelivered</c> v1 (<c>fulfillment.events</c>): the merchant's claim of delivery.</summary>
internal sealed class FulfillmentDeliveredHandler(NotificationStager stager, TimeProvider time, ILogger<FulfillmentDeliveredHandler> logger)
    : NotificationFactHandler(stager, time, logger, "fulfillment", "FulfillmentDelivered", NotificationConsumers.FulfillmentsMeterName)
{
    protected override ParsedFact? Parse(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return PayloadReader.TryGuid(payload, "orderId", out var orderId)
            && FactPayloads.OrderNumber(payload, out var orderNumber)
            && FactPayloads.Token(payload, "status", out _)
            && FactPayloads.Version(payload, "fulfillmentVersion")
            && PayloadReader.TryUtcTimestamp(payload, "deliveredAtUtc", out _)
                ? new ParsedFact(new FulfillmentDeliveredFact(FactEnvelopeOf(envelope), orderId, orderNumber))
                : null;
    }

    protected override string Reason(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return !PayloadReader.TryGuid(payload, "orderId", out _) ? "orderId"
            : !FactPayloads.OrderNumber(payload, out _) ? "orderNumber"
            : !FactPayloads.Token(payload, "status", out _) ? "status"
            : !FactPayloads.Version(payload, "fulfillmentVersion") ? "fulfillmentVersion"
            : "deliveredAtUtc";
    }
}

/// <summary><c>FulfillmentCancelled</c> v1 (<c>fulfillment.events</c>): defensive, it cannot occur today (ADR-038 section 5).</summary>
internal sealed class FulfillmentCancelledHandler(NotificationStager stager, TimeProvider time, ILogger<FulfillmentCancelledHandler> logger)
    : NotificationFactHandler(stager, time, logger, "fulfillment", "FulfillmentCancelled", NotificationConsumers.FulfillmentsMeterName)
{
    protected override ParsedFact? Parse(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return PayloadReader.TryGuid(payload, "orderId", out var orderId)
            && FactPayloads.OrderNumber(payload, out var orderNumber)
            && FactPayloads.Token(payload, "status", out _)
            && FactPayloads.Version(payload, "fulfillmentVersion")
            && FactPayloads.Token(payload, "reason", out _)
                ? new ParsedFact(new FulfillmentCancelledFact(FactEnvelopeOf(envelope), orderId, orderNumber))
                : null;
    }

    protected override string Reason(ReceivedEnvelope envelope)
    {
        var payload = envelope.Payload;
        return !PayloadReader.TryGuid(payload, "orderId", out _) ? "orderId"
            : !FactPayloads.OrderNumber(payload, out _) ? "orderNumber"
            : !FactPayloads.Token(payload, "status", out _) ? "status"
            : !FactPayloads.Version(payload, "fulfillmentVersion") ? "fulfillmentVersion"
            : "reason";
    }
}

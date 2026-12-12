using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Notification.Infrastructure.Messaging;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

/// <summary>The v1 envelopes of Order, Payment and Fulfillment as their producers write them (docs/events), for the consumer tests.</summary>
internal static class TestEvents
{
    public static readonly Guid Merchant = Guid.Parse("019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b");

    public const string OrderNumber = "EC-0000000042";

    public static JsonObject Envelope(string producer, string eventType, int version, int[] published, Guid aggregateId, Guid? tenantId, JsonObject payload, DateTimeOffset? occurredAt = null, Guid? eventId = null, string correlationId = "corr-notification-consumer") => new()
    {
        ["eventId"] = (eventId ?? Guid.CreateVersion7()).ToString("D"),
        ["eventType"] = eventType,
        ["eventVersion"] = version,
        ["publishedVersions"] = new JsonArray([.. published.Select(item => (JsonNode)item)]),
        ["producer"] = producer,
        ["aggregateId"] = aggregateId.ToString("D"),
        ["tenantId"] = tenantId?.ToString("D"),
        ["occurredAtUtc"] = Utc(occurredAt ?? DateTimeOffset.UtcNow),
        ["correlationId"] = correlationId,
        ["causationId"] = correlationId,
        ["payload"] = payload,
    };

    public static JsonObject OrderConfirmed(Guid orderId, DateTimeOffset? occurredAt = null, string correlationId = "corr-notification-consumer") =>
        Envelope("order", "OrderConfirmed", 1, [1], orderId, Merchant, new JsonObject
        {
            ["orderNumber"] = OrderNumber,
            ["status"] = "Confirmed",
            ["total"] = new JsonObject { ["amount"] = 59.97m, ["currency"] = "EUR" },
            ["paymentId"] = Guid.CreateVersion7().ToString("D"),
            ["confirmedAtUtc"] = Utc(DateTimeOffset.UtcNow),
            ["orderVersion"] = 4,
        }, occurredAt, correlationId: correlationId);

    public static JsonObject OrderExpired(Guid orderId, DateTimeOffset? occurredAt = null) =>
        Envelope("order", "OrderExpired", 1, [1], orderId, Merchant, new JsonObject
        {
            ["orderNumber"] = OrderNumber,
            ["status"] = "Expired",
            ["reason"] = "PaymentWindowElapsed",
            ["orderVersion"] = 3,
        }, occurredAt);

    public static JsonObject PaymentFailed(Guid orderId, string reason = "Declined") =>
        Envelope("payment", "PaymentFailed", 1, [1], Guid.CreateVersion7(), Merchant, new JsonObject
        {
            ["orderId"] = orderId.ToString("D"),
            ["orderNumber"] = OrderNumber,
            ["reason"] = reason,
            ["paymentVersion"] = 2,
        });

    public static JsonObject ShipmentDispatched(Guid orderId, string? tracking = "EX123456789") =>
        Envelope("fulfillment", "ShipmentDispatched", 1, [1], Guid.CreateVersion7(), Merchant, new JsonObject
        {
            ["orderId"] = orderId.ToString("D"),
            ["orderNumber"] = OrderNumber,
            ["status"] = "Shipped",
            ["fulfillmentVersion"] = 5,
            ["providerKind"] = "Manual",
            ["carrierName"] = "Example Post",
            ["trackingReference"] = tracking,
            ["dispatchedAtUtc"] = Utc(DateTimeOffset.UtcNow),
        });

    public static JsonObject FulfillmentDelivered(Guid orderId) =>
        Envelope("fulfillment", "FulfillmentDelivered", 1, [1], Guid.CreateVersion7(), Merchant, new JsonObject
        {
            ["orderId"] = orderId.ToString("D"),
            ["orderNumber"] = OrderNumber,
            ["status"] = "Delivered",
            ["fulfillmentVersion"] = 6,
            ["deliveredAtUtc"] = Utc(DateTimeOffset.UtcNow),
        });

    public static JsonObject FulfillmentCancelled(Guid orderId) =>
        Envelope("fulfillment", "FulfillmentCancelled", 1, [1], Guid.CreateVersion7(), Merchant, new JsonObject
        {
            ["orderId"] = orderId.ToString("D"),
            ["orderNumber"] = OrderNumber,
            ["status"] = "Cancelled",
            ["fulfillmentVersion"] = 3,
            ["reason"] = "OrderCancelled",
        });

    /// <summary>The routing headers every producer adds (ADR-023 section 4).</summary>
    public static Dictionary<string, string> Headers(JsonObject envelope) => new()
    {
        ["event-id"] = envelope["eventId"]!.GetValue<string>(),
        ["event-type"] = envelope["eventType"]!.GetValue<string>(),
        ["event-version"] = envelope["eventVersion"]!.GetValue<int>().ToString(CultureInfo.InvariantCulture),
        ["correlation-id"] = envelope["correlationId"]!.GetValue<string>(),
        ["content-type"] = "application/json",
    };

    public static Guid EventId(JsonObject envelope) => Guid.Parse(envelope["eventId"]!.GetValue<string>());

    public static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Reads an envelope the way the consumer does.</summary>
    public static ReceivedEnvelope Read(JsonObject envelope)
    {
        Assert.True(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(envelope.ToJsonString()), new Dictionary<string, string>(), out var read, out var failure), failure);
        return read!;
    }

    /// <summary>The registered handler of an event type under a consumer profile.</summary>
    public static IIntegrationEventHandler<NotificationDbContext> HandlerOf(WebApplicationFactory<Program> factory, InboxConsumerProfile profile, string eventType) =>
        factory.Services.GetKeyedServices<IIntegrationEventHandler<NotificationDbContext>>(profile.Key).Single(candidate => candidate.EventType == eventType);
}

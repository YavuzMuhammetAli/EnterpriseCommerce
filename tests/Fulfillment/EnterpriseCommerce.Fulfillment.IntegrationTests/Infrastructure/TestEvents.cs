using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Fulfillment.Infrastructure.Messaging;
using EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

/// <summary>Order's v1 envelopes as its producer writes them (ORDER_EVENTS.md), for Fulfillment's consumer tests.</summary>
internal static class TestEvents
{
    public static readonly Guid Merchant = Guid.Parse("019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b");

    public static JsonObject Envelope(string eventType, int version, int[] published, Guid orderId, Guid? tenantId, JsonObject payload, Guid? eventId = null, string correlationId = "corr-fulfillment-consumer") => new()
    {
        ["eventId"] = (eventId ?? Guid.CreateVersion7()).ToString("D"),
        ["eventType"] = eventType,
        ["eventVersion"] = version,
        ["publishedVersions"] = new JsonArray([.. published.Select(item => (JsonNode)item)]),
        ["producer"] = "order",
        ["aggregateId"] = orderId.ToString("D"),
        ["tenantId"] = tenantId?.ToString("D"),
        ["occurredAtUtc"] = Utc(DateTimeOffset.UtcNow),
        ["correlationId"] = correlationId,
        ["causationId"] = correlationId,
        ["payload"] = payload,
    };

    /// <summary><c>OrderCancelled</c> or <c>OrderExpired</c> v1.</summary>
    public static JsonObject Closed(string eventType, Guid orderId, Guid? tenantId = null, string? reason = null, Guid? eventId = null, string correlationId = "corr-fulfillment-consumer") =>
        Envelope(eventType, 1, [1], orderId, tenantId ?? Merchant, new JsonObject
        {
            ["orderNumber"] = "EC-0000000042",
            ["status"] = eventType == "OrderCancelled" ? "Cancelled" : "Expired",
            ["reason"] = reason ?? (eventType == "OrderCancelled" ? "CustomerRequested" : "PaymentWindowElapsed"),
            ["orderVersion"] = 3,
        }, eventId, correlationId);

    /// <summary><c>OrderConfirmed</c> v1.</summary>
    public static JsonObject Confirmed(Guid orderId, Guid? tenantId = null, Guid? eventId = null, string correlationId = "corr-fulfillment-consumer", string orderNumber = "EC-0000000042") =>
        Envelope("OrderConfirmed", 1, [1], orderId, tenantId ?? Merchant, new JsonObject
        {
            ["orderNumber"] = orderNumber,
            ["status"] = "Confirmed",
            ["total"] = new JsonObject { ["amount"] = 59.97m, ["currency"] = "EUR" },
            ["paymentId"] = Guid.CreateVersion7().ToString("D"),
            ["confirmedAtUtc"] = Utc(DateTimeOffset.UtcNow),
            ["orderVersion"] = 4,
        }, eventId, correlationId);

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

    /// <summary>
    /// Applies an Order fact through the real inbox store and handler of the host, without Kafka: the processed-event
    /// record and the effect commit together, exactly as the consumer applies a selected fact.
    /// </summary>
    public static async Task<(InboxResult Result, string Effect)> ApplyAsync(WebApplicationFactory<Program> factory, JsonObject envelope, string group = FulfillmentConsumer.GroupId)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(envelope);
        Assert.True(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(envelope.ToJsonString()), new Dictionary<string, string>(), out var read, out var failure), failure);
        var handler = factory.Services.GetKeyedServices<IIntegrationEventHandler<FulfillmentDbContext>>(FulfillmentConsumer.Profile.Key).Single(candidate => candidate.EventType == read!.EventType);
        Assert.Null(handler.Validate(read!, read!.EventVersion));
        var store = factory.Services.GetRequiredService<SqlInboxStore<FulfillmentDbContext>>();
        return await store.ApplyAsync(new ConsumedFact(read, group), handler, TestContext.Current.CancellationToken);
    }

    private static string Utc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Notification.Application.Events;
using EnterpriseCommerce.Notification.Infrastructure.Messaging;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnterpriseCommerce.Notification.UnitTests.Messaging;

/// <summary>
/// The consumers' hand-written validation of the six handled v1 payloads (ADR-044 sections 1 and 5) agrees with the committed
/// schemas under <c>docs/events/schemas</c> on a corpus of valid and invalid payloads: no runtime schema validator is
/// approved, so this test keeps the two aligned.
/// </summary>
public sealed class EventHandlerValidationTests
{
    public static TheoryData<string> EventTypes()
    {
        var data = new TheoryData<string>();
        foreach (var (eventType, _) in EventSchemas.Handled)
        {
            data.Add(eventType);
        }

        return data;
    }

    private static IIntegrationEventHandler<NotificationDbContext> HandlerOf(string eventType)
    {
        var stager = new NotificationStager(new EventStagingSettings());
        return eventType switch
        {
            "OrderConfirmed" => new OrderConfirmedHandler(stager, TimeProvider.System, NullLogger<OrderConfirmedHandler>.Instance),
            "OrderExpired" => new OrderExpiredHandler(stager, TimeProvider.System, NullLogger<OrderExpiredHandler>.Instance),
            "PaymentFailed" => new PaymentFailedHandler(stager, TimeProvider.System, NullLogger<PaymentFailedHandler>.Instance),
            "ShipmentDispatched" => new ShipmentDispatchedHandler(stager, TimeProvider.System, NullLogger<ShipmentDispatchedHandler>.Instance),
            "FulfillmentDelivered" => new FulfillmentDeliveredHandler(stager, TimeProvider.System, NullLogger<FulfillmentDeliveredHandler>.Instance),
            "FulfillmentCancelled" => new FulfillmentCancelledHandler(stager, TimeProvider.System, NullLogger<FulfillmentCancelledHandler>.Instance),
            _ => throw new ArgumentOutOfRangeException(nameof(eventType)),
        };
    }

    private static JsonObject Sample(string eventType) => JsonNode.Parse(EventSchemas.ReadSample(eventType))!.AsObject();

    private static string? Validate(string eventType, JsonObject envelope, int version = 1)
    {
        Assert.True(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(envelope.ToJsonString()), new Dictionary<string, string>(), out var read, out var failure), failure);
        return HandlerOf(eventType).Validate(read!, version);
    }

    private static bool SchemaAccepts(string eventType, JsonObject envelope)
    {
        using var document = JsonDocument.Parse(envelope["payload"]!.ToJsonString());
        return EventSchemas.PayloadAccepted(eventType, document.RootElement);
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void TheCommittedSample_IsValidForBoth(string eventType)
    {
        var sample = Sample(eventType);

        Assert.True(SchemaAccepts(eventType, sample));
        Assert.Null(Validate(eventType, sample));
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void TheHandlers_NameTheirProducerAndEvent_AndImplementOnlyVersion1(string eventType)
    {
        var handler = HandlerOf(eventType);

        Assert.Equal(eventType, handler.EventType);
        Assert.Equal(EventSchemas.FolderOf(eventType), handler.Producer);
        Assert.Equal([1], handler.ImplementedVersions.Order());
        Assert.Equal(1, handler.DefaultPreferredVersion);
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void AnotherVersion_IsRefused(string eventType) =>
        Assert.Equal("payload-invalid:version", Validate(eventType, Sample(eventType), version: 2));

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void AnEnvelopeWithoutATenant_IsRefused(string eventType)
    {
        var sample = Sample(eventType);
        sample["tenantId"] = null;

        Assert.Equal("envelope-invalid:tenantId-required", Validate(eventType, sample));
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void AddedProperties_AreValidForBoth(string eventType)
    {
        var sample = Sample(eventType);
        sample["payload"]!["addedLater"] = true;

        Assert.True(SchemaAccepts(eventType, sample));
        Assert.Null(Validate(eventType, sample));
    }

    public static TheoryData<string, string> RequiredMembers()
    {
        var data = new TheoryData<string, string>();
        foreach (var (eventType, _) in EventSchemas.Handled)
        {
            foreach (var member in JsonNode.Parse(EventSchemas.ReadSample(eventType))!["payload"]!.AsObject().Select(pair => pair.Key))
            {
                data.Add(eventType, member);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RequiredMembers))]
    public void EveryRequiredMember_WhenOmitted_IsRefusedByTheHandler_AndByTheCommittedSchema(string eventType, string member)
    {
        var sample = Sample(eventType);
        sample["payload"]!.AsObject().Remove(member);

        Assert.False(SchemaAccepts(eventType, sample), "The committed schema accepts the corpus entry: the corpus is wrong.");
        Assert.Equal($"payload-invalid:{member}", Validate(eventType, sample));
    }

    public static TheoryData<string, string, string> Violations() => new()
    {
        { "OrderConfirmed", "orderNumber", "\"42\"" },
        { "OrderConfirmed", "orderNumber", "\"EC-123456789\"" },
        { "OrderConfirmed", "orderNumber", "7" },
        { "OrderConfirmed", "status", "\"confirmed\"" },
        { "OrderConfirmed", "status", "7" },
        { "OrderConfirmed", "total", "{\"amount\":0,\"currency\":\"EUR\"}" },
        { "OrderConfirmed", "total", "{\"amount\":-5,\"currency\":\"EUR\"}" },
        { "OrderConfirmed", "total", "{\"amount\":1.001,\"currency\":\"EUR\"}" },
        { "OrderConfirmed", "total", "{\"amount\":\"59.97\",\"currency\":\"EUR\"}" },
        { "OrderConfirmed", "total", "{\"amount\":59.97,\"currency\":\"eur\"}" },
        { "OrderConfirmed", "total", "{\"amount\":59.97}" },
        { "OrderConfirmed", "total", "59.97" },
        { "OrderConfirmed", "paymentId", "\"not-a-guid\"" },
        { "OrderConfirmed", "paymentId", "7" },
        { "OrderConfirmed", "confirmedAtUtc", "\"2026-11-29T10:02:02+03:00\"" },
        { "OrderConfirmed", "confirmedAtUtc", "7" },
        { "OrderConfirmed", "orderVersion", "0" },
        { "OrderConfirmed", "orderVersion", "\"4\"" },
        { "OrderExpired", "orderNumber", "\"EC-42\"" },
        { "OrderExpired", "status", "\"\"" },
        { "OrderExpired", "reason", "\"payment window\"" },
        { "OrderExpired", "reason", "7" },
        { "OrderExpired", "orderVersion", "-1" },
        { "PaymentFailed", "orderId", "\"not-a-guid\"" },
        { "PaymentFailed", "orderId", "7" },
        { "PaymentFailed", "orderNumber", "\"42\"" },
        { "PaymentFailed", "reason", "\"declined\"" },
        { "PaymentFailed", "reason", "42" },
        { "PaymentFailed", "paymentVersion", "\"2\"" },
        { "PaymentFailed", "paymentVersion", "0" },
        { "ShipmentDispatched", "orderId", "\"not-a-guid\"" },
        { "ShipmentDispatched", "orderNumber", "\"EC-1\"" },
        { "ShipmentDispatched", "status", "\"shipped\"" },
        { "ShipmentDispatched", "fulfillmentVersion", "0" },
        { "ShipmentDispatched", "providerKind", "\"manual\"" },
        { "ShipmentDispatched", "providerKind", "7" },
        { "ShipmentDispatched", "carrierName", "\"\"" },
        { "ShipmentDispatched", "carrierName", "7" },
        { "ShipmentDispatched", "trackingReference", "\"has space\"" },
        { "ShipmentDispatched", "trackingReference", "\"\"" },
        { "ShipmentDispatched", "trackingReference", "7" },
        { "ShipmentDispatched", "dispatchedAtUtc", "\"2026-12-06T09:30:00+01:00\"" },
        { "FulfillmentDelivered", "orderId", "\"not-a-guid\"" },
        { "FulfillmentDelivered", "orderNumber", "\"EC-1\"" },
        { "FulfillmentDelivered", "status", "7" },
        { "FulfillmentDelivered", "fulfillmentVersion", "\"5\"" },
        { "FulfillmentDelivered", "deliveredAtUtc", "\"yesterday\"" },
        { "FulfillmentCancelled", "orderId", "\"not-a-guid\"" },
        { "FulfillmentCancelled", "orderNumber", "\"EC-1\"" },
        { "FulfillmentCancelled", "status", "\"cancelled\"" },
        { "FulfillmentCancelled", "fulfillmentVersion", "0" },
        { "FulfillmentCancelled", "reason", "\"order cancelled\"" },
    };

    [Theory]
    [MemberData(nameof(Violations))]
    public void AViolation_IsRefusedByTheHandler_AndByTheCommittedSchema(string eventType, string member, string value)
    {
        var sample = Sample(eventType);
        sample["payload"]![member] = JsonNode.Parse(value);

        Assert.False(SchemaAccepts(eventType, sample), "The committed schema accepts the corpus entry: the corpus is wrong.");
        Assert.Equal($"payload-invalid:{member}", Validate(eventType, sample));
    }

    [Fact]
    public void ANullTrackingReference_IsValidForBoth_ButAMissingOneIsNot()
    {
        var withNull = Sample("ShipmentDispatched");
        withNull["payload"]!["trackingReference"] = null;
        var without = Sample("ShipmentDispatched");
        without["payload"]!.AsObject().Remove("trackingReference");

        Assert.True(SchemaAccepts("ShipmentDispatched", withNull));
        Assert.Null(Validate("ShipmentDispatched", withNull));
        Assert.False(SchemaAccepts("ShipmentDispatched", without));
        Assert.Equal("payload-invalid:trackingReference", Validate("ShipmentDispatched", without));
    }

    [Theory]
    [InlineData("Declined")]
    [InlineData("PaymentWindowElapsed")]
    [InlineData("OrderClosed")]
    [InlineData("ProviderFraudCheck")]
    public void EveryPaymentFailedReason_OfTheSchemasShape_IsValid_TheDecisionIsTheStagers(string reason)
    {
        var sample = Sample("PaymentFailed");
        sample["payload"]!["reason"] = reason;

        Assert.True(SchemaAccepts("PaymentFailed", sample));
        Assert.Null(Validate("PaymentFailed", sample));
    }

    [Fact]
    public void AnUnknownProviderKind_IsValid_TheDecisionIsTheHandlers()
    {
        var sample = Sample("ShipmentDispatched");
        sample["payload"]!["providerKind"] = "Drone";

        Assert.True(SchemaAccepts("ShipmentDispatched", sample));
        Assert.Null(Validate("ShipmentDispatched", sample));
    }

    [Fact]
    public void AnOrderEvent_TakesItsOrderFromTheAggregate_AndAPaymentOrFulfillmentEventFromThePayload()
    {
        // The order's own events have no orderId member; the others must carry a valid one.
        Assert.False(Sample("OrderConfirmed")["payload"]!.AsObject().ContainsKey("orderId"));
        Assert.False(Sample("OrderExpired")["payload"]!.AsObject().ContainsKey("orderId"));
        foreach (var eventType in new[] { "PaymentFailed", "ShipmentDispatched", "FulfillmentDelivered", "FulfillmentCancelled" })
        {
            Assert.True(Sample(eventType)["payload"]!.AsObject().ContainsKey("orderId"), eventType);
        }
    }
}

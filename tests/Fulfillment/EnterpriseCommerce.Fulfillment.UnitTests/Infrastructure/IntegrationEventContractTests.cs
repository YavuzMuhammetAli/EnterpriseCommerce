using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Common;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Infrastructure.Messaging;
using EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Infrastructure;

/// <summary>
/// The producer side of Fulfillment's v1 contracts (ADR-039, FULFILLMENT_EVENTS.md) and the consumer side of Order's:
/// the mapper, the envelope values, the excluded data, and conformance with the committed schemas and golden samples.
/// </summary>
public sealed class IntegrationEventContractTests
{
    private const string Topic = "fulfillment.events";
    private const string Correlation = "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c";
    private const string Cause = "019ad2a2-1a2b-7c3d-8e4f-5a6b7c8d9e1a";

    public static TheoryData<string> EventTypes() => [.. EventSchemas.EventTypes];

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void TheGoldenSample_IsValid_AndRoundTripsWithoutDataLoss(string eventType)
    {
        // ADR-023 section 3: every sample ever published must still deserialize into the current contract.
        var sample = EventSchemas.ReadText(EventSchemas.SampleFile(eventType));
        EventSchemas.AssertValid(sample);

        var reserialized = eventType switch
        {
            "FulfillmentCreated" => IntegrationEventSerializer.Serialize(JsonSerializer.Deserialize<IntegrationEventEnvelope<FulfillmentCreatedV1Payload>>(sample, IntegrationEventSerializer.Options)!),
            "ShipmentDispatched" => IntegrationEventSerializer.Serialize(JsonSerializer.Deserialize<IntegrationEventEnvelope<ShipmentDispatchedV1Payload>>(sample, IntegrationEventSerializer.Options)!),
            "FulfillmentDelivered" => IntegrationEventSerializer.Serialize(JsonSerializer.Deserialize<IntegrationEventEnvelope<FulfillmentDeliveredV1Payload>>(sample, IntegrationEventSerializer.Options)!),
            _ => IntegrationEventSerializer.Serialize(JsonSerializer.Deserialize<IntegrationEventEnvelope<FulfillmentCancelledV1Payload>>(sample, IntegrationEventSerializer.Options)!),
        };

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(sample), JsonNode.Parse(reserialized)), reserialized);
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void TheMappersOutput_IsValid_AndHasTheShapeOfTheGoldenSample(string eventType)
    {
        var sample = JsonNode.Parse(EventSchemas.ReadText(EventSchemas.SampleFile(eventType)))!;

        var row = Assert.Single(Rows(eventType));

        EventSchemas.AssertValid(row.Envelope);
        Assert.Equal((Topic, TestData.TenantId.ToString("D"), eventType, 1), (row.Topic, row.MessageKey, row.EventType, row.EventVersion));
        Assert.Equal(Shape(sample), Shape(JsonNode.Parse(row.Envelope)!));
    }

    [Fact]
    public void TheEnvelope_StatesTheProducerTheFulfillmentAndTheCausation()
    {
        var fulfillment = TestData.Pending();

        var row = Assert.Single(Map(fulfillment));

        using var envelope = JsonDocument.Parse(row.Envelope);
        var root = envelope.RootElement;
        Assert.Equal(("fulfillment", fulfillment.Id.ToString("D"), TestData.TenantId.ToString("D")), (root.GetProperty("producer").GetString(), root.GetProperty("aggregateId").GetString(), root.GetProperty("tenantId").GetString()));
        Assert.Equal((Correlation, Cause), (root.GetProperty("correlationId").GetString(), root.GetProperty("causationId").GetString()));
        Assert.Equal([1], root.GetProperty("publishedVersions").EnumerateArray().Select(version => version.GetInt32()));
        var payload = root.GetProperty("payload");
        Assert.Equal((TestData.OrderId.ToString("D"), "EC-0000000042", "Pending", 1L, 2), (
            payload.GetProperty("orderId").GetString(),
            payload.GetProperty("orderNumber").GetString(),
            payload.GetProperty("status").GetString(),
            payload.GetProperty("fulfillmentVersion").GetInt64(),
            payload.GetProperty("lineCount").GetInt32()));
    }

    [Fact]
    public void TheTrackingReference_IsAlwaysPresent_AndNullWhenTheMerchantEnteredNone()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Packed, withShipment: false);
        fulfillment.RegisterShipment(TestData.Draft(tracking: null), TestData.Merchant, TestData.Correlation, TestData.T0.AddMinutes(10));
        fulfillment.ClearDomainEvents();
        fulfillment.Dispatch(TestData.Merchant, TestData.Correlation, TestData.T0.AddMinutes(11));

        var row = Assert.Single(Map(fulfillment));

        EventSchemas.AssertValid(row.Envelope);
        using var envelope = JsonDocument.Parse(row.Envelope);
        var tracking = envelope.RootElement.GetProperty("payload").GetProperty("trackingReference");
        Assert.Equal(JsonValueKind.Null, tracking.ValueKind);
    }

    [Fact]
    public void TheMessages_CarryNoCustomerSubjectNoteActorLineContentOrPrice()
    {
        // ADR-039 section 1: never in a message.
        var fulfillment = TestData.At(FulfillmentStatus.Packed, withShipment: true);
        fulfillment.Dispatch(TestData.Merchant, TestData.Correlation, TestData.T0.AddHours(1));
        fulfillment.ConfirmDelivery(TestData.Merchant, TestData.Correlation, TestData.T0.AddHours(2));
        var cancelled = TestData.Pending();
        cancelled.ApplyClosure("OrderCancelled", TestData.Correlation, TestData.T0.AddHours(1));

        foreach (var row in Map(fulfillment).Concat(Map(cancelled)).Concat(Map(TestData.Pending())))
        {
            foreach (var forbidden in new[]
            {
                TestData.Customer, TestData.MerchantSubject, "Fragile", "SKU-1", "Product 1", fulfillment.Lines[0].VariantId.ToString("D"), fulfillment.Lines[0].ProductId.ToString("D"),
            })
            {
                Assert.DoesNotContain(forbidden, row.Envelope, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public static TheoryData<string, Type> ContractTypes() => new()
    {
        { "envelope.v1.schema.json", typeof(IntegrationEventEnvelope<FulfillmentCreatedV1Payload>) },
        { EventSchemas.PayloadSchemaFile("FulfillmentCreated"), typeof(FulfillmentCreatedV1Payload) },
        { EventSchemas.PayloadSchemaFile("ShipmentDispatched"), typeof(ShipmentDispatchedV1Payload) },
        { EventSchemas.PayloadSchemaFile("FulfillmentDelivered"), typeof(FulfillmentDeliveredV1Payload) },
        { EventSchemas.PayloadSchemaFile("FulfillmentCancelled"), typeof(FulfillmentCancelledV1Payload) },
    };

    [Theory]
    [MemberData(nameof(ContractTypes))]
    public void TheGeneratedSchema_MatchesTheCommittedSchemasStructure(string schemaFile, Type contract)
    {
        // ADR-023 section 3: the in-box exporter's schema of the contract type against the committed file. The committed
        // file keeps its hand-written pattern, length and range constraints; the structure (property names, types and
        // required properties) must agree.
        var generated = JsonSchemaExporter.GetJsonSchemaAsNode(IntegrationEventSerializer.Options, contract).AsObject();
        var committed = JsonNode.Parse(EventSchemas.ReadText(schemaFile))!.AsObject();
        AssertSameStructure(schemaFile, committed, generated);
    }

    public static TheoryData<string> ConsumedEventTypes() => [.. EventSchemas.ConsumedEventTypes];

    [Theory]
    [MemberData(nameof(ConsumedEventTypes))]
    public void OrdersGoldenSamples_AreValid_ForTheConsumer(string eventType)
    {
        var sample = EventSchemas.ReadText(EventSchemas.SampleFile(eventType));
        EventSchemas.AssertValid(sample);

        Assert.Null(Handler(eventType).Validate(Read(sample), 1));
    }

    public static TheoryData<string, string, string> InvalidOrderPayloads() => new()
    {
        { "OrderCancelled", "reason", "\"customer requested\"" },
        { "OrderExpired", "orderNumber", "\"42\"" },
        { "OrderExpired", "orderVersion", "0" },
        { "OrderCancelled", "status", "null" },
        { "OrderConfirmed", "paymentId", "\"not-a-guid\"" },
        { "OrderConfirmed", "total", "{\"amount\":1.001,\"currency\":\"EUR\"}" },
        { "OrderConfirmed", "confirmedAtUtc", "\"2026-11-29T10:00:00+03:00\"" },
    };

    [Theory]
    [MemberData(nameof(InvalidOrderPayloads))]
    public void AnOrderPayloadTheSchemaRefuses_IsRefusedByTheConsumer_Too(string eventType, string property, string value)
    {
        var sample = JsonNode.Parse(EventSchemas.ReadText(EventSchemas.SampleFile(eventType)))!.AsObject();
        sample["payload"]![property] = JsonNode.Parse(value);
        var json = sample.ToJsonString();

        using (var document = JsonDocument.Parse(json))
        {
            Assert.False(EventSchemas.IsValidPayload(eventType, document.RootElement.GetProperty("payload")), "The test case must break the committed schema.");
        }

        Assert.NotNull(Handler(eventType).Validate(Read(json), 1));
    }

    [Theory]
    [MemberData(nameof(ConsumedEventTypes))]
    public void AnOrderEventWithoutATenant_IsRefused(string eventType)
    {
        var sample = JsonNode.Parse(EventSchemas.ReadText(EventSchemas.SampleFile(eventType)))!.AsObject();
        sample["tenantId"] = null;

        Assert.Equal("envelope-invalid:tenantId-required", Handler(eventType).Validate(Read(sample.ToJsonString()), 1));
    }

    [Fact]
    public void TheConsumersProfile_FollowsADR039()
    {
        var profile = FulfillmentConsumer.Profile;

        Assert.Equal(("Fulfillment:Consumer", "order.events", "fulfillment.orders", "fulfillment-order-consumer", "EnterpriseCommerce.Fulfillment.Consumer"),
            (profile.ConsumerSection, profile.DefaultTopic, profile.DefaultGroupId, profile.KafkaClientId, profile.MeterName));
        Assert.Equal("Fulfillment:Kafka", profile.KafkaSection);
        Assert.Equal(("fulfillment.events", "Fulfillment:Outbox", "Fulfillment:Kafka", "EnterpriseCommerce.Fulfillment.Outbox"),
            (FulfillmentOutbox.DefaultTopic, FulfillmentOutbox.OutboxSection, FulfillmentOutbox.KafkaSection, FulfillmentOutbox.MeterName));
    }

    private static List<OutboxMessage> Rows(string eventType)
    {
        FulfillmentAggregate fulfillment = eventType switch
        {
            "FulfillmentCreated" => TestData.Pending(),
            "ShipmentDispatched" => Dispatched(),
            "FulfillmentDelivered" => Delivered(),
            _ => Cancelled(),
        };
        var last = fulfillment.DomainEvents.Where(domainEvent => FulfillmentIntegrationEvents.ToFact(domainEvent).EventType == eventType).ToList();
        return [.. last.SelectMany(domainEvent => FulfillmentIntegrationEvents.ToOutboxMessages(domainEvent, new MessageMetadata(Correlation, Cause), Topic))];

        static FulfillmentAggregate Dispatched()
        {
            var fulfillment = TestData.At(FulfillmentStatus.Packed, withShipment: true);
            fulfillment.Dispatch(TestData.Merchant, TestData.Correlation, TestData.T0.AddHours(1));
            return fulfillment;
        }

        static FulfillmentAggregate Delivered()
        {
            var fulfillment = Dispatched();
            fulfillment.ConfirmDelivery(TestData.Merchant, TestData.Correlation, TestData.T0.AddHours(2));
            return fulfillment;
        }

        static FulfillmentAggregate Cancelled()
        {
            var fulfillment = TestData.Pending();
            fulfillment.ApplyClosure("OrderCancelled", TestData.Correlation, TestData.T0.AddHours(1));
            return fulfillment;
        }
    }

    private static List<OutboxMessage> Map(IHasDomainEvents aggregate) =>
        [.. aggregate.DomainEvents.SelectMany(domainEvent => FulfillmentIntegrationEvents.ToOutboxMessages(domainEvent, new MessageMetadata(Correlation, Cause), Topic))];

    private static IIntegrationEventHandler<FulfillmentDbContext> Handler(string eventType) => eventType switch
    {
        "OrderCancelled" => new OrderCancelledHandler(NullLogger<OrderCancelledHandler>.Instance),
        "OrderExpired" => new OrderExpiredHandler(NullLogger<OrderExpiredHandler>.Instance),
        _ => new OrderConfirmedHandler(NullLogger<OrderConfirmedHandler>.Instance),
    };

    private static ReceivedEnvelope Read(string json)
    {
        Assert.True(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(json), new Dictionary<string, string>(), out var envelope, out var problem), problem);
        return envelope!;
    }

    private static string Shape(JsonNode node) => node switch
    {
        JsonObject json => "{" + string.Join(",", json.Select(property => $"{property.Key}:{(property.Value is null ? "Null" : Shape(property.Value))}")) + "}",
        JsonArray array => "[" + string.Join(",", array.Take(1).Select(element => Shape(element!))) + "]",
        _ => node.GetValueKind().ToString(),
    };

    private static void AssertSameStructure(string path, JsonObject committed, JsonObject generated)
    {
        var committedProperties = committed["properties"]!.AsObject();
        var generatedProperties = generated["properties"]!.AsObject();
        Assert.Equal(committedProperties.Select(property => property.Key).Order(), generatedProperties.Select(property => property.Key).Order());
        Assert.Equal(
            committed["required"]!.AsArray().Select(name => name!.GetValue<string>()).Order(),
            generated["required"]!.AsArray().Select(name => name!.GetValue<string>()).Order());

        foreach (var (name, committedProperty) in committedProperties)
        {
            var committedType = committedProperty!["type"]?.ToJsonString();
            var generatedProperty = generatedProperties[name] as JsonObject;
            var generatedType = generatedProperty?["type"]?.ToJsonString();

            // A property written by a custom converter (the UTC timestamp) has no generated type; the encoding tests cover
            // its format. The envelope's payload is an object in the committed schema only (validated in the second step).
            if (generatedType is not null)
            {
                Assert.True(committedType == generatedType, $"{path}.{name}: committed type {committedType}, generated {generatedType}.");
            }

            if (committedProperty["properties"] is JsonObject && generatedProperty is not null)
            {
                AssertSameStructure($"{path}.{name}", committedProperty.AsObject(), generatedProperty);
            }
        }
    }
}

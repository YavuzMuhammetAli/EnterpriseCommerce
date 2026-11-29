using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Application.Payments;
using EnterpriseCommerce.Payment.Domain.Common;
using EnterpriseCommerce.Payment.Domain.Payments;
using EnterpriseCommerce.Payment.Infrastructure.Messaging;
using EnterpriseCommerce.Payment.UnitTests.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using static EnterpriseCommerce.Payment.UnitTests.Domain.PaymentFixtures;

namespace EnterpriseCommerce.Payment.UnitTests.Infrastructure;

/// <summary>
/// Payment's v1 contracts (ADR-036, ADR-023 sections 3 and 4): the producer's mapper, the excluded data, conformance
/// with the committed schemas and golden samples, and the consumer's hand-written validation of Order's payloads.
/// </summary>
public sealed class IntegrationEventContractTests
{
    private const string Topic = "payment.events";
    private const string Correlation = "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c";
    private static readonly MessageMetadata Metadata = MessageMetadata.ForRequest(Correlation)!;

    [Fact]
    public void ASuccess_MapsToOneV1Row_KeyedByTheMerchant()
    {
        var payment = PaymentFixtures.Sent(Charged);

        var row = Assert.Single(Map(payment));

        Assert.Equal((Topic, Merchant.ToString("D"), "PaymentSucceeded", 1), (row.Topic, row.MessageKey, row.EventType, row.EventVersion));
        using var envelope = JsonDocument.Parse(row.Envelope);
        var root = envelope.RootElement;
        Assert.Equal(("payment", payment.Id.ToString("D"), Merchant.ToString("D")), (root.GetProperty("producer").GetString(), root.GetProperty("aggregateId").GetString(), root.GetProperty("tenantId").GetString()));
        Assert.Equal((Correlation, Correlation), (root.GetProperty("correlationId").GetString(), root.GetProperty("causationId").GetString()));
        var payload = root.GetProperty("payload");
        Assert.Equal((payment.OrderId.ToString("D"), "EC-0000000042", 59.97m, "EUR", 2L), (
            payload.GetProperty("orderId").GetString(),
            payload.GetProperty("orderNumber").GetString(),
            payload.GetProperty("amount").GetProperty("amount").GetDecimal(),
            payload.GetProperty("amount").GetProperty("currency").GetString(),
            payload.GetProperty("paymentVersion").GetInt64()));
        Assert.EndsWith("Z", payload.GetProperty("succeededAtUtc").GetString(), StringComparison.Ordinal);
        EventSchemas.AssertValid(row.Envelope);
    }

    [Theory]
    [InlineData("sim-decline", "Declined")]
    public void AFailure_MapsWithItsReason(string method, string reason)
    {
        var payment = OrderPayment.Create(Command(method: method), Now, Lease, Now.AddMinutes(1));
        payment.MarkSending(payment.Charge, Now);
        payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.Refused("card-declined"), wasQuery: false, Now, Policy, 0.5);

        var row = Assert.Single(Map(payment));

        Assert.Equal("PaymentFailed", row.EventType);
        using var envelope = JsonDocument.Parse(row.Envelope);
        Assert.Equal(reason, envelope.RootElement.GetProperty("payload").GetProperty("reason").GetString());
        EventSchemas.AssertValid(row.Envelope);
    }

    [Fact]
    public void TheMessages_CarryNoCustomerMethodKeyOrProviderReference()
    {
        // ADR-036 section 1: the subject, the method, the idempotency data and the provider's references stay in Payment.
        var payment = PaymentFixtures.Sent(Charged);

        foreach (var row in Map(payment))
        {
            foreach (var forbidden in new[]
            {
                Customer, payment.PaymentMethod, payment.IdempotencyKey, payment.Charge.IdempotencyKey, "sim_ch_1", payment.ClientId,
                Convert.ToHexString(payment.RequestFingerprint),
            })
            {
                Assert.DoesNotContain(forbidden, row.Envelope, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void AnUnknownDomainEvent_HasNoSilentMapping() =>
        Assert.Throws<InvalidOperationException>(() => PaymentIntegrationEvents.ToFact(new UnmappedEvent(Now)));

    public static TheoryData<string> EventTypes() => [.. EventSchemas.EventTypes];

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void TheGoldenSample_IsValid_AndRoundTripsWithoutDataLoss(string eventType)
    {
        var sample = EventSchemas.ReadText(EventSchemas.SampleFile(eventType));
        EventSchemas.AssertValid(sample);

        var reserialized = eventType == "PaymentSucceeded"
            ? IntegrationEventSerializer.Serialize(JsonSerializer.Deserialize<IntegrationEventEnvelope<PaymentSucceededV1Payload>>(sample, IntegrationEventSerializer.Options)!)
            : IntegrationEventSerializer.Serialize(JsonSerializer.Deserialize<IntegrationEventEnvelope<PaymentFailedV1Payload>>(sample, IntegrationEventSerializer.Options)!);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(sample), JsonNode.Parse(reserialized)), reserialized);
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void TheMappersOutput_HasTheShapeOfTheGoldenSample(string eventType)
    {
        var sample = JsonNode.Parse(EventSchemas.ReadText(EventSchemas.SampleFile(eventType)))!;
        var payment = PaymentFixtures.Sent(eventType == "PaymentSucceeded" ? Charged : new ProviderAnswer.Refused("card-declined"));

        var row = Assert.Single(Map(payment));

        Assert.Equal(Shape(sample), Shape(JsonNode.Parse(row.Envelope)!));
    }

    public static TheoryData<string, Type> ContractTypes() => new()
    {
        { "envelope.v1.schema.json", typeof(IntegrationEventEnvelope<PaymentSucceededV1Payload>) },
        { EventSchemas.PayloadSchemaFile("PaymentSucceeded"), typeof(PaymentSucceededV1Payload) },
        { EventSchemas.PayloadSchemaFile("PaymentFailed"), typeof(PaymentFailedV1Payload) },
    };

    [Theory]
    [MemberData(nameof(ContractTypes))]
    public void TheGeneratedSchema_MatchesTheCommittedSchemasStructure(string schemaFile, Type contract)
    {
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

    [Fact]
    public void AnOrderEventWithoutATenant_IsRefused()
    {
        var sample = JsonNode.Parse(EventSchemas.ReadText(EventSchemas.SampleFile("OrderExpired")))!.AsObject();
        sample["tenantId"] = null;

        Assert.Equal("envelope-invalid:tenantId-required", Handler("OrderExpired").Validate(Read(sample.ToJsonString()), 1));
    }

    private static IIntegrationEventHandler<Payment.Infrastructure.Persistence.PaymentDbContext> Handler(string eventType) => eventType switch
    {
        "OrderCancelled" => new OrderCancelledHandler(new PaymentSettings(), NullLogger<OrderCancelledHandler>.Instance),
        "OrderExpired" => new OrderExpiredHandler(new PaymentSettings(), NullLogger<OrderExpiredHandler>.Instance),
        _ => new OrderConfirmedHandler(NullLogger<OrderConfirmedHandler>.Instance),
    };

    private static ReceivedEnvelope Read(string json)
    {
        Assert.True(EnvelopeReader.TryRead(System.Text.Encoding.UTF8.GetBytes(json), new Dictionary<string, string>(), out var envelope, out var problem), problem);
        return envelope!;
    }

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

    private static string Shape(JsonNode node) => node switch
    {
        JsonObject json => "{" + string.Join(",", json.Select(property => $"{property.Key}:{(property.Value is null ? "Null" : Shape(property.Value))}")) + "}",
        JsonArray array => "[" + string.Join(",", array.Take(1).Select(element => Shape(element!))) + "]",
        _ => node.GetValueKind().ToString(),
    };

    private static List<OutboxMessage> Map(IHasDomainEvents aggregate) =>
        [.. aggregate.DomainEvents.SelectMany(domainEvent => PaymentIntegrationEvents.ToOutboxMessages(domainEvent, Metadata, Topic))];

    private sealed record UnmappedEvent(DateTimeOffset OccurredAt) : IDomainEvent;
}

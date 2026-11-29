using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Common;
using EnterpriseCommerce.Order.Domain.Orders;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using EnterpriseCommerce.Order.UnitTests.Domain;
using static EnterpriseCommerce.Order.UnitTests.Domain.OrderFixtures;

namespace EnterpriseCommerce.Order.UnitTests.Infrastructure;

/// <summary>
/// The producer side of Order's v1 contracts (ADR-033 section 1, ADR-023 sections 3 and 4): the mapper, the envelope
/// values, the excluded data, and conformance with the committed schemas and golden samples.
/// </summary>
public sealed class IntegrationEventContractTests
{
    private const string Topic = "order.events";
    private const string Correlation = "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c";
    private static readonly MessageMetadata Metadata = MessageMetadata.ForRequest(Correlation)!;

    [Fact]
    public void AwaitingPayment_MapsToOneV1Row_KeyedByTheMerchant_WithTheTotalAndDeadline()
    {
        var (order, _, reservation) = OrderFixtures.Awaiting();

        var row = Assert.Single(Map(order));

        Assert.Equal((Topic, Merchant.ToString("D"), "OrderAwaitingPayment", 1), (row.Topic, row.MessageKey, row.EventType, row.EventVersion));
        using var envelope = JsonDocument.Parse(row.Envelope);
        var root = envelope.RootElement;
        Assert.Equal(("order", order.Id.ToString("D"), Merchant.ToString("D")), (root.GetProperty("producer").GetString(), root.GetProperty("aggregateId").GetString(), root.GetProperty("tenantId").GetString()));
        Assert.Equal((Correlation, Correlation), (root.GetProperty("correlationId").GetString(), root.GetProperty("causationId").GetString()));
        Assert.Equal([1], root.GetProperty("publishedVersions").EnumerateArray().Select(version => version.GetInt32()));
        var payload = root.GetProperty("payload");
        Assert.Equal(("EC-0000000042", "AwaitingPayment", 59.97m, "EUR", 1, 2L), (
            payload.GetProperty("orderNumber").GetString(),
            payload.GetProperty("status").GetString(),
            payload.GetProperty("total").GetProperty("amount").GetDecimal(),
            payload.GetProperty("total").GetProperty("currency").GetString(),
            payload.GetProperty("lineCount").GetInt32(),
            payload.GetProperty("orderVersion").GetInt64()));
        Assert.Equal(reservation.ExpiresAt, payload.GetProperty("paymentDueAtUtc").GetDateTimeOffset());
        Assert.EndsWith("Z", payload.GetProperty("paymentDueAtUtc").GetString(), StringComparison.Ordinal);
        EventSchemas.AssertValid(row.Envelope);
    }

    [Fact]
    public void CancellationAndExpiry_MapToTheirOwnEventTypes_WithTheirReason()
    {
        var (cancelled, cancelledSaga, _) = OrderFixtures.Awaiting();
        cancelled.ClearDomainEvents();
        cancelledSaga.Cancel(cancelled, Now);
        var (expired, expiredSaga, reservation) = OrderFixtures.Awaiting();
        expired.ClearDomainEvents();
        expiredSaga.ApplyReservationExpired(expired, reservation with { Status = ReservationState.Expired, Version = 2 }, Now);

        var rows = Map(cancelled).Concat(Map(expired)).ToList();

        Assert.Equal(["OrderCancelled", "OrderExpired"], rows.Select(row => row.EventType));
        Assert.Equal([("Cancelled", "CustomerRequested", 3L), ("Expired", "ReservationExpired", 3L)], rows.Select(Closed));
        foreach (var row in rows)
        {
            EventSchemas.AssertValid(row.Envelope);
        }
    }

    [Fact]
    public void TheMessages_CarryNoCustomerCartLineKeyOrReservation()
    {
        // ADR-023 section 4 and ADR-033 section 1: the subject, the cart, the lines, the idempotency data and the
        // reservation stay in Order.
        var (order, saga, reservation) = OrderFixtures.Awaiting();
        saga.Cancel(order, Now);

        foreach (var row in Map(order))
        {
            foreach (var forbidden in new[]
            {
                Customer, order.IdempotencyKey, order.CartId.ToString("D"), reservation.ReservationId.ToString("D"), order.Reservation.IdempotencyKey,
                order.Lines[0].Sku, order.Lines[0].Name, order.Lines[0].VariantId.ToString("D"), Convert.ToHexString(order.RequestFingerprint),
            })
            {
                Assert.DoesNotContain(forbidden, row.Envelope, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void AnUnknownDomainEvent_HasNoSilentMapping()
    {
        Assert.Throws<InvalidOperationException>(() => OrderIntegrationEvents.ToFact(new UnmappedEvent(Now)));
    }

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
            "OrderAwaitingPayment" => IntegrationEventSerializer.Serialize(JsonSerializer.Deserialize<IntegrationEventEnvelope<OrderAwaitingPaymentV1Payload>>(sample, IntegrationEventSerializer.Options)!),
            "OrderConfirmed" => IntegrationEventSerializer.Serialize(JsonSerializer.Deserialize<IntegrationEventEnvelope<OrderConfirmedV1Payload>>(sample, IntegrationEventSerializer.Options)!),
            _ => IntegrationEventSerializer.Serialize(JsonSerializer.Deserialize<IntegrationEventEnvelope<OrderClosedV1Payload>>(sample, IntegrationEventSerializer.Options)!),
        };

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(sample), JsonNode.Parse(reserialized)), reserialized);
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void TheMappersOutput_HasTheShapeOfTheGoldenSample(string eventType)
    {
        var sample = JsonNode.Parse(EventSchemas.ReadText(EventSchemas.SampleFile(eventType)))!;
        var (order, saga, reservation) = OrderFixtures.Awaiting();
        _ = eventType switch
        {
            "OrderCancelled" => saga.Cancel(order, Now) == CancelOutcome.Cancelled,
            "OrderExpired" => saga.ApplyReservationExpired(order, reservation with { Status = ReservationState.Expired, Version = 2 }, Now),
            "OrderConfirmed" => Confirm(order, saga),
            _ => true,
        };

        var row = Map(order).Last(candidate => candidate.EventType == eventType);

        Assert.Equal(Shape(sample), Shape(JsonNode.Parse(row.Envelope)!));
    }

    public static TheoryData<string, Type> ContractTypes() => new()
    {
        { "envelope.v1.schema.json", typeof(IntegrationEventEnvelope<OrderAwaitingPaymentV1Payload>) },
        { EventSchemas.PayloadSchemaFile("OrderAwaitingPayment"), typeof(OrderAwaitingPaymentV1Payload) },
        { EventSchemas.PayloadSchemaFile("OrderCancelled"), typeof(OrderClosedV1Payload) },
        { EventSchemas.PayloadSchemaFile("OrderExpired"), typeof(OrderClosedV1Payload) },
        { EventSchemas.PayloadSchemaFile("OrderConfirmed"), typeof(OrderConfirmedV1Payload) },
    };

    [Fact]
    public void AConfirmation_MapsToOrderConfirmed_WithThePaymentAndTheTotal()
    {
        var (order, saga, _) = OrderFixtures.Awaiting();
        order.ClearDomainEvents();
        Assert.True(Confirm(order, saga));

        var row = Assert.Single(Map(order));

        Assert.Equal(("OrderConfirmed", Merchant.ToString("D")), (row.EventType, row.MessageKey));
        using var envelope = JsonDocument.Parse(row.Envelope);
        var payload = envelope.RootElement.GetProperty("payload");
        Assert.Equal(("Confirmed", 59.97m, "EUR", ConfirmedPayment.ToString("D")), (
            payload.GetProperty("status").GetString(),
            payload.GetProperty("total").GetProperty("amount").GetDecimal(),
            payload.GetProperty("total").GetProperty("currency").GetString(),
            payload.GetProperty("paymentId").GetString()));
        Assert.Equal(order.Version, payload.GetProperty("orderVersion").GetInt64());
        Assert.DoesNotContain("sim-approve", row.Envelope, StringComparison.Ordinal);
        Assert.DoesNotContain(Customer, row.Envelope, StringComparison.Ordinal);
        EventSchemas.AssertValid(row.Envelope);
    }

    private static readonly Guid ConfirmedPayment = Guid.Parse("019ad2a0-1a2b-7c3d-8e4f-5a6b7c8d9e0f");

    private static bool Confirm(CustomerOrder order, Order.Domain.Checkout.CheckoutSaga saga)
    {
        saga.RequestPayment(order, "sim-approve", TimeSpan.FromMinutes(2), Now, Lease, Now.AddMinutes(1));
        saga.ApplyPaymentCreateOutcome(order, new Order.Domain.Checkout.PaymentCreateOutcome.Accepted(ConfirmedPayment), Now, OrderFixtures.Policy, 0.5);
        saga.ApplyPaymentSucceeded(order, ConfirmedPayment, order.Total, order.Currency, Now);
        return saga.ApplyCommitOutcome(order, new Order.Domain.Checkout.CommitOutcome.Committed(2), Now, OrderFixtures.Policy, 0.5) == Order.Domain.Checkout.StepResult.Advanced;
    }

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

    private static (string, string, long) Closed(OutboxMessage row)
    {
        using var envelope = JsonDocument.Parse(row.Envelope);
        var payload = envelope.RootElement.GetProperty("payload");
        return (payload.GetProperty("status").GetString()!, payload.GetProperty("reason").GetString()!, payload.GetProperty("orderVersion").GetInt64());
    }

    private static string Shape(JsonNode node) => node switch
    {
        JsonObject json => "{" + string.Join(",", json.Select(property => $"{property.Key}:{(property.Value is null ? "Null" : Shape(property.Value))}")) + "}",
        JsonArray array => "[" + string.Join(",", array.Take(1).Select(element => Shape(element!))) + "]",
        _ => node.GetValueKind().ToString(),
    };

    private static List<OutboxMessage> Map(IHasDomainEvents aggregate) =>
        [.. aggregate.DomainEvents.SelectMany(domainEvent => OrderIntegrationEvents.ToOutboxMessages(domainEvent, Metadata, Topic))];

    private sealed record UnmappedEvent(DateTimeOffset OccurredAt) : IDomainEvent;
}

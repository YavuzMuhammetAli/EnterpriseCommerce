using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corvus.Json;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using JsonObject = System.Text.Json.Nodes.JsonObject;
using ValidatorSchema = Corvus.Json.Validator.JsonSchema;

namespace EnterpriseCommerce.Order.UnitTests.Infrastructure;

/// <summary>
/// The consumer's hand-written validation of Payment's <c>PaymentSucceeded</c> and <c>PaymentFailed</c> v1 payloads
/// (ADR-036 section 5) agrees with the committed schemas under <c>docs/events/schemas/payment</c> on a corpus of valid
/// and invalid payloads: no runtime schema validator is approved, so this test keeps the two aligned.
/// </summary>
public sealed class PaymentResultValidationTests
{
    public static TheoryData<string> EventTypes() => ["PaymentSucceeded", "PaymentFailed"];

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void TheCommittedSample_IsValidForBoth(string eventType)
    {
        var sample = Sample(eventType);

        Assert.True(SchemaAccepts(eventType, sample));
        Assert.Null(Validate(eventType, sample));
    }

    public static TheoryData<string, string, string> Violations() => new()
    {
        { "PaymentSucceeded", "orderId", "\"not-a-guid\"" },
        { "PaymentSucceeded", "orderNumber", "\"42\"" },
        { "PaymentSucceeded", "amount", "{\"amount\":0,\"currency\":\"EUR\"}" },
        { "PaymentSucceeded", "amount", "{\"amount\":1.001,\"currency\":\"EUR\"}" },
        { "PaymentSucceeded", "amount", "{\"amount\":1,\"currency\":\"eur\"}" },
        { "PaymentSucceeded", "succeededAtUtc", "\"2026-11-29T10:00:00+03:00\"" },
        { "PaymentSucceeded", "paymentVersion", "0" },
        { "PaymentFailed", "reason", "\"declined\"" },
        { "PaymentFailed", "reason", "42" },
        { "PaymentFailed", "paymentVersion", "\"2\"" },
    };

    [Theory]
    [MemberData(nameof(Violations))]
    public void AViolation_IsRefusedByTheHandler_AndByTheCommittedSchema(string eventType, string property, string value)
    {
        var sample = Sample(eventType);
        sample["payload"]![property] = JsonNode.Parse(value);

        Assert.False(SchemaAccepts(eventType, sample), "The committed schema accepts the corpus entry: the corpus is wrong.");
        Assert.StartsWith("payload-invalid:", Validate(eventType, sample), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(EventTypes))]
    public void AnUnknownReasonAndAddedProperties_AreValidForBoth(string eventType)
    {
        var sample = Sample(eventType);
        sample["payload"]!["addedLater"] = true;
        if (eventType == "PaymentFailed")
        {
            sample["payload"]!["reason"] = "ProviderFraudCheck";
        }

        Assert.True(SchemaAccepts(eventType, sample));
        Assert.Null(Validate(eventType, sample));
    }

    [Fact]
    public void AnEnvelopeWithoutATenant_IsRefused()
    {
        var sample = Sample("PaymentSucceeded");
        sample["tenantId"] = null;

        Assert.Equal("envelope-invalid:tenantId-required", Validate("PaymentSucceeded", sample));
    }

    private static string? Validate(string eventType, JsonObject envelope)
    {
        Assert.True(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(envelope.ToJsonString()), new Dictionary<string, string>(), out var read, out var failure), failure);
        IIntegrationEventHandler<Order.Infrastructure.Persistence.OrderDbContext> handler = eventType == "PaymentSucceeded"
            ? new PaymentSucceededHandler(NullLogger<PaymentSucceededHandler>.Instance)
            : new PaymentFailedHandler(NullLogger<PaymentFailedHandler>.Instance);
        return handler.Validate(read!, 1);
    }

    private static bool SchemaAccepts(string eventType, JsonObject envelope)
    {
        var schema = ValidatorSchema.FromFile(EventSchemas.PathOf(Path.Combine("payment", $"{eventType}.v1.schema.json")), new ValidatorSchema.Options(alwaysAssertFormat: true));
        using var document = JsonDocument.Parse(envelope["payload"]!.ToJsonString());
        return schema.Validate(document.RootElement, ValidationLevel.Flag).IsValid;
    }

    private static JsonObject Sample(string eventType) =>
        JsonNode.Parse(EventSchemas.ReadText(Path.Combine("payment", "samples", $"{eventType}.v1.json")))!.AsObject();
}

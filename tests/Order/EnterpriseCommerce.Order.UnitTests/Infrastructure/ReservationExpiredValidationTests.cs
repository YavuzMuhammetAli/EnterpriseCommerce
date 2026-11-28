using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corvus.Json;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using JsonArray = System.Text.Json.Nodes.JsonArray;
using JsonObject = System.Text.Json.Nodes.JsonObject;
using ValidatorSchema = Corvus.Json.Validator.JsonSchema;

namespace EnterpriseCommerce.Order.UnitTests.Infrastructure;

/// <summary>
/// The consumer's hand-written validation of Inventory's <c>ReservationExpired</c> v1 payload (ADR-033 section 6)
/// agrees with the committed schema <c>docs/events/schemas/inventory/ReservationExpired.v1.schema.json</c> on a corpus
/// of valid and invalid payloads: no runtime schema validator is approved, so this test keeps the two aligned.
/// </summary>
public sealed class ReservationExpiredValidationTests
{
    private static readonly Lazy<ValidatorSchema> Schema = new(() =>
        ValidatorSchema.FromFile(EventSchemas.PathOf(Path.Combine("inventory", "ReservationExpired.v1.schema.json")), new ValidatorSchema.Options(alwaysAssertFormat: true)));

    private readonly ReservationExpiredHandler _handler = new(NullLogger<ReservationExpiredHandler>.Instance);

    [Fact]
    public void TheCommittedSample_IsValidForBoth()
    {
        var sample = Sample();

        Assert.True(SchemaAccepts(sample));
        Assert.Null(Validate(sample));
    }

    public static TheoryData<string, string> Violations() => new()
    {
        { "status", "\"expired\"" },
        { "status", "\"\"" },
        { "status", "42" },
        { "lines", "[]" },
        { "lines", "{}" },
        { "lines", "[42]" },
        { "lines/0/inventoryItemId", "\"019AB9A3-1111-7AAA-8BBB-0C1D2E3F4A5B\"" },
        { "lines/0/productId", "\"not-a-guid\"" },
        { "lines/0/variantId", "null" },
        { "lines/0/quantity", "0" },
        { "lines/0/quantity", "1000001" },
        { "lines/0/quantity", "1.5" },
        { "lines/0/quantity", "\"2\"" },
        { "expiresAtUtc", "\"2026-11-24T10:35:30.456+00:00\"" },
        { "expiresAtUtc", "\"yesterday\"" },
        { "reference", "\"\"" },
        { "reference", "\"order 1\"" },
        { "reference", "\"" + new string('r', 65) + "\"" },
        { "reference", "42" },
        { "reservationVersion", "0" },
        { "reservationVersion", "\"2\"" },
    };

    [Theory]
    [MemberData(nameof(Violations))]
    public void AViolation_IsRefusedByTheHandler_AndByTheCommittedSchema(string path, string value)
    {
        var sample = Sample();
        Set(sample, path, JsonNode.Parse(value));

        Assert.False(SchemaAccepts(sample), "The committed schema accepts the corpus entry: the corpus is wrong.");
        Assert.StartsWith("payload-invalid:", Validate(sample), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("lines")]
    [InlineData("expiresAtUtc")]
    [InlineData("reference")]
    [InlineData("reservationVersion")]
    [InlineData("lines/0/inventoryItemId")]
    [InlineData("lines/0/quantity")]
    public void AMissingRequiredProperty_IsRefusedByBoth(string path)
    {
        var sample = Sample();
        var (parent, name) = Parent(sample, path);
        parent.AsObject().Remove(name);

        Assert.False(SchemaAccepts(sample));
        Assert.NotNull(Validate(sample));
    }

    [Fact]
    public void FiftyLines_ANullReference_AnUnknownStatusAndAddedProperties_AreValidForBoth()
    {
        var sample = Sample();
        var line = sample["payload"]!["lines"]![0]!.ToJsonString();
        sample["payload"]!["lines"] = new JsonArray([.. Enumerable.Range(0, 50).Select(_ => JsonNode.Parse(line))]);
        sample["payload"]!["reference"] = null;
        sample["payload"]!["status"] = "TimedOut";
        sample["payload"]!["addedLater"] = true;
        sample["payload"]!["lines"]![0]!["addedLater"] = "tolerated";

        Assert.True(SchemaAccepts(sample));
        Assert.Null(Validate(sample));

        sample["payload"]!["lines"]!.AsArray().Add(JsonNode.Parse(line));
        Assert.False(SchemaAccepts(sample));
        Assert.Equal("payload-invalid:lines", Validate(sample));
    }

    [Fact]
    public void AnEnvelopeWithoutATenant_IsRefused_BecauseTheEffectIsScopedToTheTenant()
    {
        // The envelope schema allows a null tenant; Order's consumer needs it to scope the effect (ADR-014).
        var sample = Sample();
        sample["tenantId"] = null;

        Assert.Equal("envelope-invalid:tenantId-required", Validate(sample));
    }

    private string? Validate(JsonObject envelope)
    {
        Assert.True(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(envelope.ToJsonString()), new Dictionary<string, string>(), out var read, out var failure), failure);
        return _handler.Validate(read!, 1);
    }

    private static bool SchemaAccepts(JsonObject envelope)
    {
        using var document = JsonDocument.Parse(envelope["payload"]!.ToJsonString());
        return Schema.Value.Validate(document.RootElement, ValidationLevel.Flag).IsValid;
    }

    private static JsonObject Sample() =>
        JsonNode.Parse(EventSchemas.ReadText(Path.Combine("inventory", "samples", "ReservationExpired.v1.json")))!.AsObject();

    private static void Set(JsonObject envelope, string path, JsonNode? value)
    {
        var (parent, name) = Parent(envelope, path);
        parent[name] = value;
    }

    private static (JsonNode Parent, string Name) Parent(JsonObject envelope, string path)
    {
        var segments = path.Split('/');
        JsonNode node = envelope["payload"]!;
        foreach (var segment in segments[..^1])
        {
            node = int.TryParse(segment, out var index) ? node[index]! : node[segment]!;
        }

        return (node, segments[^1]);
    }
}

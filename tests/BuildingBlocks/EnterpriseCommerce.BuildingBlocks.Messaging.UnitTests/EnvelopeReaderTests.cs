using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corvus.Json;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using JsonArray = System.Text.Json.Nodes.JsonArray;
using JsonObject = System.Text.Json.Nodes.JsonObject;
using ValidatorSchema = Corvus.Json.Validator.JsonSchema;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.UnitTests;

/// <summary>
/// The hand-written envelope validation of the inbox consumer (ADR-033 section 4) against the committed
/// <c>envelope.v1.schema.json</c>: on a corpus of valid and invalid envelopes, the reader agrees with the schema
/// validator (test-only), and it adds the rules the schema cannot state (version publication, headers, size).
/// </summary>
public sealed class EnvelopeReaderTests
{
    private static readonly Lazy<ValidatorSchema> Schema = new(() =>
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "docs", "events", "schemas", "envelope.v1.schema.json");
            if (File.Exists(path))
            {
                return ValidatorSchema.FromFile(path, new ValidatorSchema.Options(alwaysAssertFormat: true));
            }
        }

        throw new InvalidOperationException("envelope.v1.schema.json was not found.");
    });

    private static readonly Dictionary<string, string> NoHeaders = [];

    [Fact]
    public void AValidEnvelope_IsRead_WithEveryField()
    {
        var envelope = Read(Valid());

        Assert.Equal(Guid.Parse("019ab9b7-1a2b-7c3d-8e4f-5a6b7c8d9e2b"), envelope.EventId);
        Assert.Equal(("ReservationExpired", 1, "inventory"), (envelope.EventType, envelope.EventVersion, envelope.Producer));
        Assert.Equal([1], envelope.PublishedVersions);
        Assert.Equal(Guid.Parse("019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b"), envelope.TenantId);
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 10, 28, 2, 789, TimeSpan.Zero), envelope.OccurredAtUtc);
        Assert.Equal(("corr-1", "corr-1"), (envelope.CorrelationId, envelope.CausationId));
        Assert.Equal("Expired", envelope.Payload.GetProperty("status").GetString());
    }

    public static TheoryData<string, string> SchemaViolations() => new()
    {
        { "eventId", "\"not-a-guid\"" },
        { "eventId", "\"019AB9B7-1A2B-7C3D-8E4F-5A6B7C8D9E2B\"" },
        { "eventId", "\"019ab9b7-1a2b-4c3d-8e4f-5a6b7c8d9e2b\"" },
        { "eventType", "\"reservationExpired\"" },
        { "eventType", "42" },
        { "eventVersion", "0" },
        { "eventVersion", "\"1\"" },
        { "publishedVersions", "[]" },
        { "publishedVersions", "[1, 1]" },
        { "publishedVersions", "[0]" },
        { "publishedVersions", "\"1\"" },
        { "producer", "\"Inventory\"" },
        { "producer", "\"inventory-\"" },
        { "aggregateId", "\"019AB9B0-5D6E-7F80-9A1B-2C3D4E5F6A7B\"" },
        { "tenantId", "\"tenant\"" },
        { "occurredAtUtc", "\"2026-11-24T10:28:02.789+00:00\"" },
        { "correlationId", "\"bad id\"" },
        { "correlationId", "\"\"" },
        { "causationId", "\"" + new string('c', 65) + "\"" },
        { "payload", "[]" },
        { "payload", "null" },
    };

    [Theory]
    [MemberData(nameof(SchemaViolations))]
    public void ASchemaViolation_IsRefusedByTheReader_AndByTheCommittedSchema(string property, string value)
    {
        var json = Valid();
        json[property] = JsonNode.Parse(value);

        Assert.False(SchemaAccepts(json), "The committed schema accepts the corpus entry: the corpus is wrong.");
        Assert.False(TryRead(json, out _, out var failure));
        Assert.StartsWith("envelope-", failure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("eventId")]
    [InlineData("eventType")]
    [InlineData("eventVersion")]
    [InlineData("publishedVersions")]
    [InlineData("producer")]
    [InlineData("aggregateId")]
    [InlineData("tenantId")]
    [InlineData("occurredAtUtc")]
    [InlineData("correlationId")]
    [InlineData("causationId")]
    [InlineData("payload")]
    public void AMissingRequiredProperty_IsRefusedByBoth(string property)
    {
        var json = Valid();
        json.Remove(property);

        Assert.False(SchemaAccepts(json));
        Assert.False(TryRead(json, out _, out _));
    }

    [Fact]
    public void ANullTenant_AndAnUnknownProperty_AreValidForBoth()
    {
        var json = Valid();
        json["tenantId"] = null;
        json["addedLater"] = "tolerated";

        Assert.True(SchemaAccepts(json));
        Assert.Null(Read(json).TenantId);
    }

    [Fact]
    public void AnEventVersionMissingFromPublishedVersions_IsMalformed()
    {
        var json = Valid();
        json["eventVersion"] = 2;
        json["publishedVersions"] = new JsonArray(1);

        Assert.True(SchemaAccepts(json), "The schema cannot state this rule; the reader does (ADR-023 section 7).");
        Assert.False(TryRead(json, out _, out var failure));
        Assert.Equal("version-not-published", failure);
    }

    [Theory]
    [InlineData("event-id", "019ab9b7-0000-7c3d-8e4f-5a6b7c8d9e2b")]
    [InlineData("event-type", "ReservationReleased")]
    [InlineData("event-version", "2")]
    [InlineData("correlation-id", "other")]
    public void AHeaderThatDisagreesWithTheBody_IsMalformed(string header, string value)
    {
        Assert.False(EnvelopeReader.TryRead(Bytes(Valid()), new Dictionary<string, string> { [header] = value }, out _, out var failure));
        Assert.Equal($"header-mismatch:{header}", failure);
    }

    [Fact]
    public void AgreeingHeaders_AreAccepted()
    {
        var headers = new Dictionary<string, string>
        {
            ["event-id"] = "019ab9b7-1a2b-7c3d-8e4f-5a6b7c8d9e2b",
            ["event-type"] = "ReservationExpired",
            ["event-version"] = "1",
            ["correlation-id"] = "corr-1",
            ["content-type"] = "application/json",
        };

        Assert.True(EnvelopeReader.TryRead(Bytes(Valid()), headers, out _, out _));
    }

    [Theory]
    [InlineData("not json", "envelope-not-json")]
    [InlineData("[1,2]", "envelope-not-an-object")]
    [InlineData("\"text\"", "envelope-not-an-object")]
    public void AMessageThatIsNotAnEnvelope_IsMalformed(string body, string expected)
    {
        Assert.False(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(body), NoHeaders, out _, out var failure));
        Assert.Equal(expected, failure);
    }

    [Fact]
    public void AnEnvelopeAbove64KiB_IsMalformed()
    {
        var json = Valid();
        json["payload"]!["padding"] = new string('x', OutboxMessage.EnvelopeMaxBytes);

        Assert.False(TryRead(json, out _, out var failure));
        Assert.Equal("envelope-too-large", failure);
    }

    private static JsonObject Valid() => JsonNode.Parse("""
        {
          "eventId": "019ab9b7-1a2b-7c3d-8e4f-5a6b7c8d9e2b", "eventType": "ReservationExpired", "eventVersion": 1, "publishedVersions": [1],
          "producer": "inventory", "aggregateId": "019ab9b0-5d6e-7f80-9a1b-2c3d4e5f6a7b", "tenantId": "019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b",
          "occurredAtUtc": "2026-11-24T10:28:02.789Z", "correlationId": "corr-1", "causationId": "corr-1", "payload": { "status": "Expired" }
        }
        """)!.AsObject();

    private static bool SchemaAccepts(JsonObject json)
    {
        using var document = JsonDocument.Parse(json.ToJsonString());
        return Schema.Value.Validate(document.RootElement, ValidationLevel.Flag).IsValid;
    }

    private static ReceivedEnvelope Read(JsonObject json)
    {
        Assert.True(SchemaAccepts(json));
        Assert.True(TryRead(json, out var envelope, out var failure), failure);
        return envelope!;
    }

    private static bool TryRead(JsonObject json, out ReceivedEnvelope? envelope, out string? failure) =>
        EnvelopeReader.TryRead(Bytes(json), NoHeaders, out envelope, out failure);

    private static byte[] Bytes(JsonObject json) => Encoding.UTF8.GetBytes(json.ToJsonString());
}

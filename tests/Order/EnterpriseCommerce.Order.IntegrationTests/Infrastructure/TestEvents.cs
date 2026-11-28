using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Order.IntegrationTests.Infrastructure;

/// <summary>Envelopes of the committed contracts, as a producer writes them, for the consumer tests.</summary>
internal static class TestEvents
{
    public static readonly string[] Versions1 = ["1"];

    /// <summary>A complete envelope. <paramref name="eventId"/> is the fact's identity, shared by its versions.</summary>
    public static JsonObject Envelope(string producer, string eventType, int version, int[] published, Guid aggregateId, Guid? tenantId, JsonObject payload, Guid? eventId = null, string correlationId = "corr-consumer-test") => new()
    {
        ["eventId"] = (eventId ?? Guid.CreateVersion7()).ToString("D"),
        ["eventType"] = eventType,
        ["eventVersion"] = version,
        ["publishedVersions"] = new JsonArray([.. published.Select(item => (JsonNode)item)]),
        ["producer"] = producer,
        ["aggregateId"] = aggregateId.ToString("D"),
        ["tenantId"] = tenantId?.ToString("D"),
        ["occurredAtUtc"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture),
        ["correlationId"] = correlationId,
        ["causationId"] = correlationId,
        ["payload"] = payload,
    };

    /// <summary>Inventory's <c>ReservationExpired</c> v1 (docs/events/schemas/inventory/ReservationExpired.v1.schema.json).</summary>
    public static JsonObject ReservationExpired(Guid tenantId, Guid reservationId, string? reference, IEnumerable<(Guid VariantId, int Quantity)> lines, Guid? eventId = null, string status = "Expired") =>
        Envelope("inventory", "ReservationExpired", 1, [1], reservationId, tenantId, new JsonObject
        {
            ["status"] = status,
            ["lines"] = new JsonArray([.. lines.Select(line => (JsonNode)new JsonObject
            {
                ["inventoryItemId"] = Guid.CreateVersion7().ToString("D"),
                ["productId"] = Guid.CreateVersion7().ToString("D"),
                ["variantId"] = line.VariantId.ToString("D"),
                ["quantity"] = line.Quantity,
            })]),
            ["expiresAtUtc"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture),
            ["reference"] = reference,
            ["reservationVersion"] = 2,
        }, eventId);

    /// <summary>The routing headers every producer adds (ADR-023 section 4).</summary>
    public static Dictionary<string, string> Headers(JsonObject envelope) => new()
    {
        ["event-id"] = envelope["eventId"]!.GetValue<string>(),
        ["event-type"] = envelope["eventType"]!.GetValue<string>(),
        ["event-version"] = envelope["eventVersion"]!.GetValue<int>().ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["correlation-id"] = envelope["correlationId"]!.GetValue<string>(),
        ["content-type"] = "application/json",
    };

    /// <summary>
    /// A synthetic fact of a synthetic producer, in version 1 or 2, for the version-selection acceptance tests. Every
    /// version of one fact shares its event ID, its aggregate (the event ID) and its tenant, so they share a partition.
    /// </summary>
    public static JsonObject TestFact(Guid eventId, int version, int[] published, string value, Guid? tenantId = null, string eventType = TestFactHandler.DefaultEventType) =>
        Envelope(TestFactHandler.TestProducer, eventType, version, published, eventId, tenantId ?? eventId,
            version == 1 ? new JsonObject { ["value"] = value } : new JsonObject { ["valueV2"] = value }, eventId);
}

/// <summary>
/// A synthetic consumer handler for the acceptance tests of PHASE_3_S4_EVENT_FLOW.md section 8: version 1 has
/// <c>value</c>, version 2 renamed it <c>valueV2</c> (a breaking change). Its projection is a test table written in the
/// transaction of the processed-event record, so its state can be compared field by field across arrival orders.
/// </summary>
internal sealed class TestFactHandler(string eventType = TestFactHandler.DefaultEventType) : IIntegrationEventHandler<OrderDbContext>
{
    public const string TestProducer = "test-producer";
    public const string DefaultEventType = "TestFactRecorded";
    public const string ProjectionTable = "TestProjection";

    /// <summary>Deterministic failures to throw before applying, per fact value: the poison tests.</summary>
    public ConcurrentDictionary<string, int> FailuresLeft { get; } = new(StringComparer.Ordinal);

    /// <summary>Transient (SQL-like) failures to throw before applying, per fact value: the database-outage tests.</summary>
    public ConcurrentDictionary<string, int> TransientFailuresLeft { get; } = new(StringComparer.Ordinal);

    public string Producer => TestProducer;

    public string EventType { get; } = eventType;

    public IReadOnlySet<int> ImplementedVersions { get; } = new HashSet<int> { 1, 2 };

    public int DefaultPreferredVersion => 2;

    public static string CreateTableSql => $"IF OBJECT_ID('{ProjectionTable}') IS NULL CREATE TABLE {ProjectionTable} (FactId uniqueidentifier PRIMARY KEY, AppliedVersion int NOT NULL, Value nvarchar(100) NOT NULL)";

    public string? Validate(ReceivedEnvelope envelope, int version)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return envelope.Payload.TryGetProperty(version == 1 ? "value" : "valueV2", out var value) && value.ValueKind == JsonValueKind.String
            ? null
            : "payload-invalid:value";
    }

    public async Task<string> ApplyAsync(OrderDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(fact);
        var version = fact.Envelope.EventVersion;
        var value = fact.Envelope.Payload.GetProperty(version == 1 ? "value" : "valueV2").GetString()!;
        if (TransientFailuresLeft.TryGetValue(value, out var transient) && transient > 0)
        {
            TransientFailuresLeft[value] = transient - 1;
            throw new TimeoutException("A simulated database outage.");
        }

        if (FailuresLeft.TryGetValue(value, out var left) && left > 0)
        {
            FailuresLeft[value] = left - 1;
            throw new InvalidOperationException("A simulated consumer defect.");
        }

        await context.Database.ExecuteSqlAsync(
            $"INSERT INTO TestProjection (FactId, AppliedVersion, Value) VALUES ({fact.Envelope.EventId}, {version}, {value})", cancellationToken);
        return "projected";
    }
}

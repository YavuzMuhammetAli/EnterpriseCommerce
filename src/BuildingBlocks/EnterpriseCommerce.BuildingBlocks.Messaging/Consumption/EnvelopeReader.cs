using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

/// <summary>A received message whose envelope is valid (ADR-023 section 4).</summary>
public sealed record ReceivedEnvelope(
    Guid EventId,
    string EventType,
    int EventVersion,
    IReadOnlyList<int> PublishedVersions,
    string Producer,
    Guid AggregateId,
    Guid? TenantId,
    DateTimeOffset OccurredAtUtc,
    string CorrelationId,
    string CausationId,
    JsonElement Payload);

/// <summary>
/// Reads and validates a message's envelope (ADR-033 section 4). It is hand-written code that mirrors
/// <c>docs/events/schemas/envelope.v1.schema.json</c> rule for rule: no runtime JSON Schema validator is approved, and a
/// test checks this reader against the committed schema with the test-only validator. Beyond the schema it requires the
/// size of at most 64 KiB, an <c>eventVersion</c> that is in <c>publishedVersions</c>, and Kafka headers that agree
/// with the body (ADR-023 section 4: the body is authoritative, so a disagreement is malformed).
/// </summary>
/// <remarks>Every failure is a short, bounded reason, safe to log and to put in a dead-letter header.</remarks>
public static partial class EnvelopeReader
{
    public static bool TryRead(ReadOnlySpan<byte> body, IReadOnlyDictionary<string, string> headers, out ReceivedEnvelope? envelope, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(headers);
        envelope = null;
        if (body.Length > OutboxMessage.EnvelopeMaxBytes)
        {
            failure = "envelope-too-large";
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body.ToArray());
        }
        catch (JsonException)
        {
            failure = "envelope-not-json";
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                failure = "envelope-not-an-object";
                return false;
            }

            failure = Check(root, out var fields);
            if (failure is not null)
            {
                return false;
            }

            var (eventId, eventType, eventVersion, publishedVersions, producer, aggregateId, tenantId, occurredAt, correlationId, causationId, payload) = fields;

            // ADR-023 section 7: a message whose eventVersion is not in its publishedVersions is malformed.
            if (!publishedVersions.Contains(eventVersion))
            {
                failure = "version-not-published";
                return false;
            }

            foreach (var (header, value) in new[]
            {
                ("event-id", eventId), ("event-type", eventType), ("event-version", eventVersion.ToString(CultureInfo.InvariantCulture)), ("correlation-id", correlationId),
            })
            {
                if (headers.TryGetValue(header, out var sent) && !string.Equals(sent, value, StringComparison.Ordinal))
                {
                    failure = $"header-mismatch:{header}";
                    return false;
                }
            }

            envelope = new ReceivedEnvelope(
                Guid.ParseExact(eventId, "D"),
                eventType,
                eventVersion,
                publishedVersions,
                producer,
                Guid.ParseExact(aggregateId, "D"),
                tenantId,
                occurredAt,
                correlationId,
                causationId,
                payload.Clone());
            failure = null;
            return true;
        }
    }

    /// <summary>Every rule of the envelope schema, in its property order; the first failure's reason, or <c>null</c>.</summary>
    private static string? Check(JsonElement root, out Fields fields)
    {
        fields = default;
        if (!TryString(root, "eventId", EventIdPattern(), out var eventId))
        {
            return "envelope-invalid:eventId";
        }

        if (!TryString(root, "eventType", EventTypePattern(), out var eventType))
        {
            return "envelope-invalid:eventType";
        }

        if (!TryPositiveInt(root, "eventVersion", out var eventVersion))
        {
            return "envelope-invalid:eventVersion";
        }

        if (!TryVersions(root, out var publishedVersions))
        {
            return "envelope-invalid:publishedVersions";
        }

        if (!TryString(root, "producer", ProducerPattern(), out var producer))
        {
            return "envelope-invalid:producer";
        }

        if (!TryString(root, "aggregateId", GuidPattern(), out var aggregateId))
        {
            return "envelope-invalid:aggregateId";
        }

        if (!TryTenant(root, out var tenantId))
        {
            return "envelope-invalid:tenantId";
        }

        if (!TryTimestamp(root, out var occurredAt))
        {
            return "envelope-invalid:occurredAtUtc";
        }

        if (!TryString(root, "correlationId", TracePattern(), out var correlationId))
        {
            return "envelope-invalid:correlationId";
        }

        if (!TryString(root, "causationId", TracePattern(), out var causationId))
        {
            return "envelope-invalid:causationId";
        }

        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            return "envelope-invalid:payload";
        }

        fields = new Fields(eventId, eventType, eventVersion, publishedVersions, producer, aggregateId, tenantId, occurredAt, correlationId, causationId, payload);
        return null;
    }

    /// <summary>The headers of a Kafka message as UTF-8 strings (the last value of a repeated header wins).</summary>
    public static IReadOnlyDictionary<string, string> Headers(IEnumerable<(string Key, byte[] Value)> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in headers)
        {
            result[key] = Encoding.UTF8.GetString(value);
        }

        return result;
    }

    private static bool TryString(JsonElement root, string name, Regex pattern, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString()!;
        return pattern.IsMatch(value);
    }

    private static bool TryPositiveInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value) && value >= 1;
    }

    private static bool TryVersions(JsonElement root, out List<int> versions)
    {
        versions = [];
        if (!root.TryGetProperty("publishedVersions", out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
        {
            return false;
        }

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var version) || version < 1 || versions.Contains(version))
            {
                return false;
            }

            versions.Add(version);
        }

        return true;
    }

    private static bool TryTenant(JsonElement root, out Guid? tenantId)
    {
        tenantId = null;
        if (!root.TryGetProperty("tenantId", out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.String || !GuidPattern().IsMatch(property.GetString()!))
        {
            return false;
        }

        tenantId = Guid.ParseExact(property.GetString()!, "D");
        return true;
    }

    private static bool TryTimestamp(JsonElement root, out DateTimeOffset value)
    {
        value = default;
        return root.TryGetProperty("occurredAtUtc", out var property)
            && property.ValueKind == JsonValueKind.String
            && property.GetString() is { } text
            && text.EndsWith('Z')
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }

    private readonly record struct Fields(
        string EventId,
        string EventType,
        int EventVersion,
        List<int> PublishedVersions,
        string Producer,
        string AggregateId,
        Guid? TenantId,
        DateTimeOffset OccurredAt,
        string CorrelationId,
        string CausationId,
        JsonElement Payload);

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex EventIdPattern();

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{1,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex EventTypePattern();

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex ProducerPattern();

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex GuidPattern();

    [GeneratedRegex("^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TracePattern();
}

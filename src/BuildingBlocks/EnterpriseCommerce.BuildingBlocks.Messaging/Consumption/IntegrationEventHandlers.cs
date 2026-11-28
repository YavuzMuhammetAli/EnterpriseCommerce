using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

/// <summary>
/// The version selection of ADR-023 section 7: given the versions a consumer supports (<c>S</c>), its one preferred
/// version (<c>p</c>, in <c>S</c>) and a fact's <c>publishedVersions</c> (<c>P</c>), the selected version is <c>p</c>
/// when <c>p</c> is in <c>P</c>, otherwise the highest version in both <c>S</c> and <c>P</c>; none is unsupported. The
/// result depends only on (<c>S</c>, <c>p</c>, <c>P</c>), so a fact is applied from the same version in every arrival
/// order.
/// </summary>
public static class VersionSelector
{
    public static int? Select(IReadOnlySet<int> supported, int preferred, IReadOnlyList<int> published)
    {
        ArgumentNullException.ThrowIfNull(supported);
        ArgumentNullException.ThrowIfNull(published);
        if (!supported.Contains(preferred))
        {
            throw new ArgumentException("The preferred version must be a supported version.", nameof(preferred));
        }

        if (published.Contains(preferred))
        {
            return preferred;
        }

        var common = published.Where(supported.Contains).ToList();
        return common.Count == 0 ? null : common.Max();
    }
}

/// <summary>A fact to apply: its envelope and the selected version it arrived in.</summary>
public sealed record ConsumedFact(ReceivedEnvelope Envelope, string ConsumerGroup);

/// <summary>
/// One event type a consumer applies (ADR-033 section 4). The service implements it in its Infrastructure: it validates
/// the payload of each implemented version and applies the fact to its own <c>DbContext</c>, inside the transaction of
/// the processed-event record. The block knows no business type.
/// </summary>
/// <typeparam name="TContext">The consuming service's <c>DbContext</c>, which maps <see cref="InboxModel.MapProcessedEvents"/>.</typeparam>
public interface IIntegrationEventHandler<in TContext>
    where TContext : DbContext
{
    /// <summary>The producer of the event type, for example <c>inventory</c>.</summary>
    string Producer { get; }

    /// <summary>The event type, for example <c>ReservationExpired</c>.</summary>
    string EventType { get; }

    /// <summary>The payload versions this code can validate and apply. The deployment's supported set is a subset.</summary>
    IReadOnlySet<int> ImplementedVersions { get; }

    /// <summary>The preferred version when the deployment does not set one.</summary>
    int DefaultPreferredVersion { get; }

    /// <summary>
    /// Validates the payload of <paramref name="version"/> and its envelope (for example a required tenant), mirroring the
    /// committed payload schema; <c>null</c> when valid, otherwise a bounded reason. An invalid message is dead-lettered.
    /// </summary>
    string? Validate(ReceivedEnvelope envelope, int version);

    /// <summary>
    /// Applies the fact to <paramref name="context"/>, inside the transaction that holds its processed-event record; the
    /// caller saves and commits. Returns a bounded label of the effect, for the metrics. A SQL Server failure is
    /// transient and retried; any other exception is a processing failure, dead-lettered after the attempt bound.
    /// </summary>
    Task<string> ApplyAsync(TContext context, ConsumedFact fact, CancellationToken cancellationToken);
}

/// <summary>A handler's payload, validated by its own checks: the strict readers it uses.</summary>
public static class PayloadReader
{
    public static bool TryString(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString()!;
        return true;
    }

    public static bool TryGuid(JsonElement element, string name, out Guid value)
    {
        value = Guid.Empty;
        return element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(property.GetString(), "D", out value)
            && property.GetString() == value.ToString("D");
    }

    public static bool TryInt(JsonElement element, string name, int minimum, int maximum, out int value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value)
            && value >= minimum && value <= maximum;
    }

    public static bool TryLong(JsonElement element, string name, long minimum, out long value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out value) && value >= minimum;
    }

    /// <summary>An ISO-8601 UTC timestamp with a trailing <c>Z</c>.</summary>
    public static bool TryUtcTimestamp(JsonElement element, string name, out DateTimeOffset value)
    {
        value = default;
        return element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
            && property.GetString() is { } text
            && text.EndsWith('Z')
            && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out value);
    }
}

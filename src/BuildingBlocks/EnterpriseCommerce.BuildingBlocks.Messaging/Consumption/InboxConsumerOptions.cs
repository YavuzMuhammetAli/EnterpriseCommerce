using System.Text.RegularExpressions;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

/// <summary>
/// What makes the shared inbox consumer one service's consumer (ADR-033 section 4): its settings section, the topic and
/// group it defaults to, and the names that identify it to Kafka and to monitoring. Fixed in code by the service.
/// </summary>
public sealed partial record InboxConsumerProfile
{
    /// <summary>The settings section of <see cref="InboxConsumerOptions"/>, for example <c>Order:Consumer</c>.</summary>
    public required string ConsumerSection { get; init; }

    /// <summary>The settings section of the broker connection, shared with the service's relay, for example <c>Order:Kafka</c>.</summary>
    public required string KafkaSection { get; init; }

    /// <summary>The topic consumed, for example <c>inventory.events</c>.</summary>
    public required string DefaultTopic { get; init; }

    /// <summary>The consumer group, <c>&lt;consumer-service&gt;.&lt;purpose&gt;</c> (ADR-023 section 2).</summary>
    public required string DefaultGroupId { get; init; }

    /// <summary>The consumer's <c>client.id</c>.</summary>
    public required string KafkaClientId { get; init; }

    /// <summary>The consumer's meter name, for example <c>EnterpriseCommerce.Order.Consumer</c>.</summary>
    public required string MeterName { get; init; }

    /// <summary>The document that lists the allowed settings, named in startup validation errors.</summary>
    public required string SettingsReference { get; init; }

    /// <summary>
    /// The key of this consumer's registrations (options name, keyed services): its settings section, unique within a
    /// service (ADR-036 section 4).
    /// </summary>
    public string Key => ConsumerSection;

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(ConsumerSection) || string.IsNullOrWhiteSpace(KafkaSection) || ConsumerSection == KafkaSection)
        {
            yield return "ConsumerSection and KafkaSection must be two different, non-empty settings sections.";
        }

        if (!NamePattern().IsMatch(DefaultTopic ?? string.Empty) || !NamePattern().IsMatch(DefaultGroupId ?? string.Empty) || !NamePattern().IsMatch(KafkaClientId ?? string.Empty))
        {
            yield return "DefaultTopic, DefaultGroupId and KafkaClientId must be 1 to 249 lowercase letters, digits, '.' and '-' (ADR-023 section 2).";
        }

        if (string.IsNullOrWhiteSpace(MeterName) || string.IsNullOrWhiteSpace(SettingsReference))
        {
            yield return "MeterName and SettingsReference are required.";
        }
    }

    [GeneratedRegex("^[a-z0-9.-]{1,249}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}

/// <summary>The deployment's declaration for one event type (ADR-023 section 7): the supported versions and the preferred one.</summary>
public sealed class ConsumedEventOptions
{
    /// <summary>The supported versions <c>S</c>; empty means every implemented version.</summary>
    public int[] SupportedVersions { get; set; } = [];

    /// <summary>The preferred version <c>p</c>, in <c>S</c>; <c>null</c> means the handler's default.</summary>
    public int? PreferredVersion { get; set; }
}

/// <summary>The inbox consumer's settings (ADR-033 section 4). Bound from the profile's consumer section.</summary>
public sealed class InboxConsumerOptions
{
    public bool Enabled { get; set; } = true;

    public string Topic { get; set; } = string.Empty;

    public string GroupId { get; set; } = string.Empty;

    /// <summary>The dead-letter topic; empty means <c>&lt;group&gt;.dlt</c> (ADR-023 section 2).</summary>
    public string DeadLetterTopic { get; set; } = string.Empty;

    /// <summary>Attempts of a schema-valid message whose processing fails deterministically, before it is dead-lettered. 1 to 100.</summary>
    public int MaxProcessingAttempts { get; set; } = 5;

    /// <summary>The first retry delay of a failing message. 10 milliseconds to 1 minute.</summary>
    public TimeSpan RetryInitialBackoff { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The cap of the retry delay, below the broker's poll interval. Up to 2 minutes.</summary>
    public TimeSpan RetryMaxBackoff { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long processed-event records are kept: at least the topic's retention plus the longest planned replay window
    /// (ADR-023 section 7), never less than 8 days.
    /// </summary>
    public TimeSpan ProcessedEventRetention { get; set; } = TimeSpan.FromDays(30);

    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromHours(1);

    public int CleanupBatchSize { get; set; } = 1000;

    /// <summary>A running consumer that has not polled for this long is reported <c>Degraded</c>.</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The declaration per event type, by event type name.</summary>
    public Dictionary<string, ConsumedEventOptions> Events { get; set; } = new(StringComparer.Ordinal);

    public string EffectiveDeadLetterTopic => DeadLetterTopic is { Length: > 0 } topic ? topic : $"{GroupId}.dlt";

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(Topic) || string.IsNullOrWhiteSpace(GroupId))
        {
            yield return "Topic and GroupId are required.";
        }

        if (MaxProcessingAttempts is < 1 or > 100)
        {
            yield return "MaxProcessingAttempts must be 1 to 100.";
        }

        if (RetryInitialBackoff < TimeSpan.FromMilliseconds(10) || RetryInitialBackoff > TimeSpan.FromMinutes(1) || RetryMaxBackoff < RetryInitialBackoff || RetryMaxBackoff > TimeSpan.FromMinutes(2))
        {
            yield return "RetryInitialBackoff must be 10 milliseconds to 1 minute, and RetryMaxBackoff at least it and at most 2 minutes.";
        }

        if (ProcessedEventRetention < TimeSpan.FromDays(8))
        {
            yield return "ProcessedEventRetention must be at least 8 days: the topic's 7-day retention plus a replay window (ADR-023 section 7).";
        }

        if (CleanupInterval < TimeSpan.FromMinutes(1) || CleanupInterval > TimeSpan.FromDays(1) || CleanupBatchSize is < 1 or > 100_000)
        {
            yield return "CleanupInterval must be 1 minute to 1 day, and CleanupBatchSize 1 to 100,000.";
        }

        if (StaleAfter < TimeSpan.FromSeconds(10) || StaleAfter > TimeSpan.FromHours(1))
        {
            yield return "StaleAfter must be 10 seconds to 1 hour.";
        }
    }
}

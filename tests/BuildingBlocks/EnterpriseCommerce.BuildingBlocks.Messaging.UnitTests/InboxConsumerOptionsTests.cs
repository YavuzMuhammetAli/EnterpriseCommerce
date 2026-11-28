using System.Text.Json;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.UnitTests;

/// <summary>The consumer's settings, profile and version declarations (ADR-023 section 7, ADR-033 section 4).</summary>
public sealed class InboxConsumerOptionsTests
{
    [Fact]
    public void TheDefaults_AreValid_AndTheDeadLetterTopicFollowsTheGroup()
    {
        var options = new InboxConsumerOptions { Topic = "inventory.events", GroupId = "order.inventory-reservations" };

        Assert.Empty(options.Validate());
        Assert.Equal("order.inventory-reservations.dlt", options.EffectiveDeadLetterTopic);
        Assert.Equal((5, TimeSpan.FromDays(30)), (options.MaxProcessingAttempts, options.ProcessedEventRetention));
    }

    [Fact]
    public void ARetentionShorterThanTheTopicsPlusAReplayDay_IsRefused()
    {
        // ADR-023 section 7: a record deleted earlier would let a replay apply its fact again.
        var options = new InboxConsumerOptions { Topic = "t", GroupId = "g", ProcessedEventRetention = TimeSpan.FromDays(7) };

        Assert.Contains(options.Validate(), problem => problem.Contains("ProcessedEventRetention", StringComparison.Ordinal));
    }

    [Fact]
    public void OutOfRangeValues_AreRefused()
    {
        var options = new InboxConsumerOptions
        {
            Topic = "",
            GroupId = "g",
            MaxProcessingAttempts = 0,
            RetryInitialBackoff = TimeSpan.FromMinutes(2),
            CleanupBatchSize = 0,
            StaleAfter = TimeSpan.Zero,
        };

        Assert.Equal(5, options.Validate().Count());
    }

    [Fact]
    public void AProfile_NeedsValidNames()
    {
        var profile = new InboxConsumerProfile
        {
            ConsumerSection = "Order:Consumer",
            KafkaSection = "Order:Consumer",
            DefaultTopic = "Inventory_Events",
            DefaultGroupId = "order.inventory-reservations",
            KafkaClientId = "order-consumer",
            MeterName = "",
            SettingsReference = "x",
        };

        Assert.Equal(3, profile.Validate().Count());
    }

    [Fact]
    public void TheDeclaration_MustUseImplementedVersions_AndAPreferredSupportedOne()
    {
        var handler = new Handler();
        var problems = (InboxConsumerOptions options) => InboxServiceCollectionExtensions.DeclarationProblems<DbContext>(options, [handler]).ToList();

        Assert.Empty(problems(new InboxConsumerOptions()));
        Assert.Empty(problems(Declared([1], 1)));
        Assert.Single(problems(Declared([1, 3], 1)));
        Assert.Single(problems(Declared([1], 2)));
        Assert.Single(problems(new InboxConsumerOptions { Events = { ["Unknown"] = new ConsumedEventOptions() } }));
    }

    private static InboxConsumerOptions Declared(int[] supported, int preferred) =>
        new() { Events = { ["TestFact"] = new ConsumedEventOptions { SupportedVersions = supported, PreferredVersion = preferred } } };

    private sealed class Handler : IIntegrationEventHandler<DbContext>
    {
        public string Producer => "test";

        public string EventType => "TestFact";

        public IReadOnlySet<int> ImplementedVersions { get; } = new HashSet<int> { 1, 2 };

        public int DefaultPreferredVersion => 2;

        public string? Validate(ReceivedEnvelope envelope, int version) => null;

        public Task<string> ApplyAsync(DbContext context, ConsumedFact fact, CancellationToken cancellationToken) => Task.FromResult("applied");
    }
}

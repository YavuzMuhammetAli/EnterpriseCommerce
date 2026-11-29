using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.UnitTests;

/// <summary>
/// Several inbox consumers in one service (ADR-036 section 4): each profile has its own options, handlers, state, health
/// check and hosted consumer, and a declaration is validated against its own consumer's handlers only.
/// </summary>
public sealed class InboxRegistrationTests
{
    private static readonly InboxConsumerProfile First = Profile("Svc:FirstConsumer", "first.events", "svc.first");
    private static readonly InboxConsumerProfile Second = Profile("Svc:SecondConsumer", "second.events", "svc.second");

    [Fact]
    public void TwoProfiles_RegisterTwoHostedConsumers_WithTheirOwnOptions()
    {
        using var provider = Build(new Dictionary<string, string?> { ["Svc:SecondConsumer:MaxProcessingAttempts"] = "7" });

        Assert.Equal(2, provider.GetServices<IHostedService>().OfType<KafkaInboxConsumer<SampleContext>>().Count());
        var first = InboxServiceCollectionExtensions.OptionsOf(provider, First.Key);
        var second = InboxServiceCollectionExtensions.OptionsOf(provider, Second.Key);
        Assert.Equal(("first.events", "svc.first", 5), (first.Topic, first.GroupId, first.MaxProcessingAttempts));
        Assert.Equal(("second.events", "svc.second", 7), (second.Topic, second.GroupId, second.MaxProcessingAttempts));
    }

    [Fact]
    public void AHandler_BelongsToItsOwnConsumerOnly()
    {
        using var provider = Build();

        Assert.Equal(["FirstFact"], provider.GetKeyedServices<IIntegrationEventHandler<SampleContext>>(First.Key).Select(handler => handler.EventType));
        Assert.Equal(["SecondFact"], provider.GetKeyedServices<IIntegrationEventHandler<SampleContext>>(Second.Key).Select(handler => handler.EventType));
        Assert.Empty(provider.GetServices<IIntegrationEventHandler<SampleContext>>());
    }

    [Fact]
    public void ADeclaration_IsValidatedAgainstItsOwnConsumersHandlers()
    {
        // SecondFact has a handler, but in the other consumer: the first consumer's declaration of it is refused.
        using var provider = Build(new Dictionary<string, string?> { ["Svc:FirstConsumer:Events:SecondFact:PreferredVersion"] = "1" });

        Assert.Throws<OptionsValidationException>(() => InboxServiceCollectionExtensions.OptionsOf(provider, First.Key));
        Assert.Equal("second.events", InboxServiceCollectionExtensions.OptionsOf(provider, Second.Key).Topic);
    }

    [Fact]
    public void EachConsumer_HasItsOwnStateAndHealthCheck()
    {
        using var provider = Build();

        var firstState = provider.GetRequiredKeyedService<InboxConsumerState>(First.Key);
        var secondState = provider.GetRequiredKeyedService<InboxConsumerState>(Second.Key);
        Assert.NotSame(firstState, secondState);
        Assert.NotSame(provider.GetRequiredKeyedService<InboxConsumerHealthCheck>(First.Key), provider.GetRequiredKeyedService<InboxConsumerHealthCheck>(Second.Key));

        var registration = InboxServiceCollectionExtensions.ConsumerHealthCheck(Second, "second-consumer", HealthStatus.Degraded, ["consumer"], TimeSpan.FromSeconds(5));
        Assert.Same(provider.GetRequiredKeyedService<InboxConsumerHealthCheck>(Second.Key), registration.Factory(provider));
        Assert.Equal(("second-consumer", HealthStatus.Degraded), (registration.Name, registration.FailureStatus));
    }

    [Fact]
    public async Task AStoppedConsumer_DegradesOnlyItsOwnHealthCheck()
    {
        using var provider = Build();
        provider.GetRequiredKeyedService<InboxConsumerState>(First.Key).Disabled();

        var first = await provider.GetRequiredKeyedService<InboxConsumerHealthCheck>(First.Key).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);
        var second = await provider.GetRequiredKeyedService<InboxConsumerHealthCheck>(Second.Key).CheckHealthAsync(new HealthCheckContext(), TestContext.Current.CancellationToken);

        Assert.Equal((HealthStatus.Healthy, HealthStatus.Degraded), (first.Status, second.Status));
    }

    [Fact]
    public void TheSameProfile_CannotBeRegisteredTwice()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddSqlServerInboxConsumer<SampleContext>(configuration, First);

        Assert.Throws<ArgumentException>(() => services.AddSqlServerInboxConsumer<SampleContext>(configuration, First));
    }

    private static ServiceProvider Build(Dictionary<string, string?>? settings = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<KafkaOptions>();
        services.AddInboxEventHandler<SampleContext, FirstHandler>(First);
        services.AddInboxEventHandler<SampleContext, SecondHandler>(Second);
        services.AddSqlServerInboxConsumer<SampleContext>(configuration, First);
        services.AddSqlServerInboxConsumer<SampleContext>(configuration, Second);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static InboxConsumerProfile Profile(string section, string topic, string group) => new()
    {
        ConsumerSection = section,
        KafkaSection = "Svc:Kafka",
        DefaultTopic = topic,
        DefaultGroupId = group,
        KafkaClientId = group.Replace('.', '-') + "-consumer",
        MeterName = "Test." + section.Replace(':', '.'),
        SettingsReference = "the test",
    };

    private sealed class SampleContext(DbContextOptions<SampleContext> options) : DbContext(options);

    private abstract class Handler(string eventType) : IIntegrationEventHandler<SampleContext>
    {
        public string Producer => "test";

        public string EventType => eventType;

        public IReadOnlySet<int> ImplementedVersions { get; } = new HashSet<int> { 1 };

        public int DefaultPreferredVersion => 1;

        public string? Validate(ReceivedEnvelope envelope, int version) => null;

        public Task<string> ApplyAsync(SampleContext context, ConsumedFact fact, CancellationToken cancellationToken) => Task.FromResult("applied");
    }

    private sealed class FirstHandler() : Handler("FirstFact");

    private sealed class SecondHandler() : Handler("SecondFact");
}

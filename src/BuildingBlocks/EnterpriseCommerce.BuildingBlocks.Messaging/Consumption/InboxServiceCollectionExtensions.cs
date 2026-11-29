using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

/// <summary>
/// Registers a service's inbox consumers (ADR-033 section 4, ADR-036 section 4). A service may register one consumer per
/// profile: each has its own named options, state, health check, metrics and hosted Kafka consumer, all keyed by
/// <see cref="InboxConsumerProfile.Key"/>, and receives only the handlers registered for its profile.
/// </summary>
public static class InboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers the consumer of the profile's topic and group with its settings (validated at startup), the SQL Server
    /// inbox on <typeparamref name="TContext"/>, the state and the health check. The service registers the consumer's
    /// handlers with <see cref="AddInboxEventHandler{TContext, THandler}"/>. The broker connection comes from the
    /// profile's Kafka section, registered by the service's outbox relay; without a broker in Development the consumer
    /// is disabled.
    /// </summary>
    /// <exception cref="ArgumentException">The profile is invalid, or a consumer with its key is already registered.</exception>
    public static IServiceCollection AddSqlServerInboxConsumer<TContext>(this IServiceCollection services, IConfiguration configuration, InboxConsumerProfile profile)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(profile);

        var problems = profile.Validate().ToList();
        if (problems.Count > 0)
        {
            throw new ArgumentException($"The inbox consumer profile is invalid: {string.Join(" ", problems)}", nameof(profile));
        }

        var key = profile.Key;
        if (services.Any(descriptor => descriptor.IsKeyedService && descriptor.ServiceType == typeof(InboxConsumerProfile) && Equals(descriptor.ServiceKey, key)))
        {
            throw new ArgumentException($"An inbox consumer with the settings section {key} is already registered.", nameof(profile));
        }

        services.AddKeyedSingleton(key, profile);
        services.AddOptions<InboxConsumerOptions>(key)
            .Configure(options =>
            {
                options.Topic = profile.DefaultTopic;
                options.GroupId = profile.DefaultGroupId;
            })
            .Bind(configuration.GetSection(profile.ConsumerSection))
            .Validate(options => !options.Validate().Any(), $"{profile.ConsumerSection} is invalid: see {profile.SettingsReference} for the allowed values.")
            .Validate<IServiceProvider>(
                (options, provider) => !DeclarationProblems(options, provider.GetKeyedServices<IIntegrationEventHandler<TContext>>(key)).Any(),
                $"{profile.ConsumerSection}:Events is invalid: every supported version must be implemented, and the preferred version supported (ADR-023 section 7).")
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SqlInboxStore<TContext>>();
        services.AddKeyedSingleton(key, (provider, _) => new InboxConsumerState(provider.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton(key, (provider, _) => new InboxConsumerHealthCheck(
            provider.GetRequiredKeyedService<InboxConsumerState>(key),
            OptionsOf(provider, key),
            provider.GetRequiredService<TimeProvider>()));

        // Not AddHostedService: it would skip a second consumer of the same context (TryAddEnumerable by type).
        services.AddSingleton<IHostedService>(provider => new KafkaInboxConsumer<TContext>(
            OptionsOf(provider, key),
            provider.GetRequiredService<IOptions<KafkaOptions>>(),
            profile,
            provider.GetKeyedServices<IIntegrationEventHandler<TContext>>(key),
            provider.GetRequiredService<SqlInboxStore<TContext>>(),
            provider.GetRequiredKeyedService<InboxConsumerState>(key),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<KafkaInboxConsumer<TContext>>>()));
        return services;
    }

    /// <summary>Registers a handler of the consumer of <paramref name="profile"/>; it belongs to that consumer only.</summary>
    public static IServiceCollection AddInboxEventHandler<TContext, THandler>(this IServiceCollection services, InboxConsumerProfile profile)
        where TContext : DbContext
        where THandler : class, IIntegrationEventHandler<TContext>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(profile);
        services.AddKeyedSingleton<IIntegrationEventHandler<TContext>, THandler>(profile.Key);
        return services;
    }

    /// <summary>
    /// The health check registration of the consumer of <paramref name="profile"/> under <paramref name="name"/>, for the
    /// service's health checks builder. A service with several consumers adds one per consumer with the same tag, so that
    /// one endpoint reports them all.
    /// </summary>
    public static HealthCheckRegistration ConsumerHealthCheck(
        InboxConsumerProfile profile,
        string name,
        HealthStatus failureStatus,
        IEnumerable<string> tags,
        TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var key = profile.Key;
        return new HealthCheckRegistration(name, provider => provider.GetRequiredKeyedService<InboxConsumerHealthCheck>(key), failureStatus, tags, timeout);
    }

    /// <summary>The validated settings of the consumer keyed <paramref name="key"/>.</summary>
    public static InboxConsumerOptions OptionsOf(IServiceProvider provider, string key)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.GetRequiredService<IOptionsMonitor<InboxConsumerOptions>>().Get(key);
    }

    /// <summary>The errors of the deployment's version declarations against the implemented handlers.</summary>
    public static IEnumerable<string> DeclarationProblems<TContext>(InboxConsumerOptions options, IEnumerable<IIntegrationEventHandler<TContext>> handlers)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handlers);
        var byType = handlers.ToDictionary(handler => handler.EventType, StringComparer.Ordinal);
        foreach (var handler in byType.Values)
        {
            var declared = options.Events.GetValueOrDefault(handler.EventType);
            var supported = declared is { SupportedVersions.Length: > 0 } ? declared.SupportedVersions.ToHashSet() : handler.ImplementedVersions.ToHashSet();
            var preferred = declared?.PreferredVersion ?? handler.DefaultPreferredVersion;
            if (!supported.IsSubsetOf(handler.ImplementedVersions))
            {
                yield return $"{handler.EventType}: a supported version is not implemented.";
            }

            if (!supported.Contains(preferred))
            {
                yield return $"{handler.EventType}: the preferred version is not supported.";
            }
        }

        foreach (var name in options.Events.Keys.Where(name => !byType.ContainsKey(name)))
        {
            yield return $"{name}: no handler implements this event type.";
        }
    }
}

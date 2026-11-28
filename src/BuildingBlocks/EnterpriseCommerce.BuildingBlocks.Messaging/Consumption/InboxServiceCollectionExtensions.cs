using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;

/// <summary>Registers one service's inbox consumer (ADR-033 section 4).</summary>
public static class InboxServiceCollectionExtensions
{
    /// <summary>
    /// Registers the consumer of the profile's topic and group with its settings (validated at startup), the SQL Server
    /// inbox on <typeparamref name="TContext"/>, the state and the health check. The service registers its handlers as
    /// <see cref="IIntegrationEventHandler{TContext}"/>. The broker connection comes from the profile's Kafka section,
    /// registered by the service's outbox relay; without a broker in Development the consumer is disabled.
    /// </summary>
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

        services.AddSingleton(profile);
        services.AddOptions<InboxConsumerOptions>()
            .Configure(options =>
            {
                options.Topic = profile.DefaultTopic;
                options.GroupId = profile.DefaultGroupId;
            })
            .Bind(configuration.GetSection(profile.ConsumerSection))
            .Validate(options => !options.Validate().Any(), $"{profile.ConsumerSection} is invalid: see {profile.SettingsReference} for the allowed values.")
            .ValidateOnStart();
        services.AddOptions<InboxConsumerOptions>()
            .Validate<IEnumerable<IIntegrationEventHandler<TContext>>>(
                (options, handlers) => !DeclarationProblems(options, handlers).Any(),
                $"{profile.ConsumerSection}:Events is invalid: every supported version must be implemented, and the preferred version supported (ADR-023 section 7).");

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<InboxConsumerState>();
        services.AddSingleton<SqlInboxStore<TContext>>();
        services.AddSingleton<InboxConsumerHealthCheck>();
        services.AddHostedService<KafkaInboxConsumer<TContext>>();
        return services;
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

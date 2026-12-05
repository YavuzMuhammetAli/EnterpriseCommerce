using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using EnterpriseCommerce.Fulfillment.Application.Intakes;
using EnterpriseCommerce.Fulfillment.Infrastructure.Messaging;
using EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;
using EnterpriseCommerce.Fulfillment.Infrastructure.Processing;
using EnterpriseCommerce.Fulfillment.Infrastructure.ServiceClients;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Fulfillment.Infrastructure;

/// <summary>
/// Registers the Infrastructure-layer implementations: the service's own SQL Server persistence (ADR-037), the
/// transactional outbox with its relay (ADR-039 section 1), the consumer of Order's events (ADR-039 section 4), the
/// intake worker and the client of Order's fulfillment snapshot (ADR-038).
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddFulfillmentInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Read lazily, so that hosts and tests can supply the value through any configuration source.
        // Never committed: set ConnectionStrings__FulfillmentDatabase in the environment or user secrets.
        services.AddOptions<FulfillmentDatabaseOptions>()
            .Configure(options => options.ConnectionString = configuration.GetConnectionString(FulfillmentDatabaseOptions.ConnectionStringName))
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.ConnectionString),
                $"ConnectionStrings:{FulfillmentDatabaseOptions.ConnectionStringName} is required.")
            .ValidateOnStart();

        services.AddDbContext<FulfillmentDbContext>((provider, options) =>
            options.UseSqlServer(provider.GetRequiredService<IOptions<FulfillmentDatabaseOptions>>().Value.ConnectionString));

        services.AddSingleton<IFulfillmentWriteGate, FulfillmentWriteGate>();
        services.AddScoped<IFulfillmentQueries, FulfillmentQueries>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<FulfillmentDatabaseHealthCheck>();

        AddIntake(services, configuration);

        // The outbox settings, the topic of every new row, and the relay that publishes committed rows to Kafka
        // (ADR-023 sections 5 and 6, ADR-039 section 1), from the shared block. Without a broker in Development the relay
        // is disabled and events stay pending.
        services.AddSqlServerOutboxRelay<FulfillmentDbContext>(
            configuration,
            FulfillmentOutbox.Profile,
            provider => provider.GetRequiredService<IOptions<FulfillmentDatabaseOptions>>().Value.ConnectionString);

        // Order's confirmations and closures through the inbox (ADR-039 section 4), on the relay's broker settings.
        // Without a broker in Development it is disabled: no fulfillment is created.
        services.AddInboxEventHandler<FulfillmentDbContext, OrderConfirmedHandler>(FulfillmentConsumer.Profile);
        services.AddInboxEventHandler<FulfillmentDbContext, OrderCancelledHandler>(FulfillmentConsumer.Profile);
        services.AddInboxEventHandler<FulfillmentDbContext, OrderExpiredHandler>(FulfillmentConsumer.Profile);
        services.AddSqlServerInboxConsumer<FulfillmentDbContext>(configuration, FulfillmentConsumer.Profile);
        return services;
    }

    /// <summary>
    /// The intake worker on every instance (ADR-038 section 3; multi-instance safe without a leader) and the
    /// <c>svc-fulfillment</c> client of Order's fulfillment snapshot. Outside Development the client and the address are
    /// required; in Development an unconfigured call gives no usable answer, so intakes wait and retry.
    /// </summary>
    private static void AddIntake(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<IntakeWorkerOptions>()
            .Bind(configuration.GetSection(IntakeWorkerOptions.SectionName))
            .Validate(settings => !settings.Validate().Any(), $"{IntakeWorkerOptions.SectionName} is invalid: see FULFILLMENT_OPERATIONS.md section 2 for the allowed values.")
            .ValidateOnStart();
        services.AddSingleton<IntakeClaimStore>();
        services.AddSingleton<IntakeWorkerState>();
        services.AddSingleton<IntakeRunner>();
        services.AddSingleton<IntakeHealthCheck>();
        services.AddHostedService<IntakeWorker>();

        services.AddOptions<ServiceClientOptions>()
            .Bind(configuration.GetSection(ServiceClientOptions.SectionName))
            .PostConfigure(options => options.Issuer ??= Uri.TryCreate(configuration["Fulfillment:Authentication:Issuer"], UriKind.Absolute, out var issuer) ? issuer : null)
            .Validate<IHostEnvironment>(
                (options, environment) => !options.Validate(environment.IsDevelopment()).Any(),
                $"{ServiceClientOptions.SectionName} is invalid (ADR-038): see FULFILLMENT_OPERATIONS.md section 2 for the required values.")
            .ValidateOnStart();
        services.AddOptions<OrderSnapshotOptions>()
            .Bind(configuration.GetSection(OrderSnapshotOptions.Section))
            // The service client's own section, unvalidated: its errors are reported by its own validation.
            .Validate<IHostEnvironment>(
                (options, environment) => !options.Validate(
                    environment.IsDevelopment(),
                    (configuration.GetSection(ServiceClientOptions.SectionName).Get<ServiceClientOptions>() ?? new ServiceClientOptions()).IsSpecified).Any(),
                $"{OrderSnapshotOptions.Section} is invalid (ADR-038): see FULFILLMENT_OPERATIONS.md section 2 for the required values.")
            .ValidateOnStart();

        services.AddOptions<MembershipVerificationOptions>()
            .Bind(configuration.GetSection(MembershipVerificationOptions.Section))
            .Validate<IHostEnvironment>(
                (options, environment) => !options.Validate(
                    environment.IsDevelopment(),
                    (configuration.GetSection(ServiceClientOptions.SectionName).Get<ServiceClientOptions>() ?? new ServiceClientOptions()).IsSpecified).Any(),
                $"{MembershipVerificationOptions.Section} is invalid (ADR-025): see FULFILLMENT_OPERATIONS.md section 2 for the required values.")
            .ValidateOnStart();

        services.AddSingleton<FulfillmentServiceTokenProvider>();
        services.AddHttpClient(FulfillmentServiceTokenProvider.HttpClientName, (provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<ServiceClientOptions>>().Value.Timeout);
        services.AddHttpClient<IOrderSnapshotClient, OrderSnapshotClient>((provider, client) =>
        {
            client.Timeout = provider.GetRequiredService<IOptions<OrderSnapshotOptions>>().Value.Timeout;
            client.MaxResponseContentBufferSize = OrderSnapshotOptions.MaxResponseBytes;
        });
        services.AddHttpClient<IMembershipVerifier, TenantMerchantMembershipVerifier>((provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<MembershipVerificationOptions>>().Value.Timeout);
        services.AddScoped<IntakeProcessor>();
    }
}

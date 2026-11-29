using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Application.Payments;
using EnterpriseCommerce.Payment.Application.Providers;
using EnterpriseCommerce.Payment.Infrastructure.Messaging;
using EnterpriseCommerce.Payment.Infrastructure.Persistence;
using EnterpriseCommerce.Payment.Infrastructure.Processing;
using EnterpriseCommerce.Payment.Infrastructure.Providers;
using EnterpriseCommerce.Payment.Infrastructure.Providers.Simulated;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Payment.Infrastructure;

/// <summary>
/// Registers the Infrastructure-layer implementations: the service's own SQL Server persistence, the payment provider,
/// the payment worker, the transactional outbox with its relay, and the consumer of Order's events (ADR-034 to ADR-036).
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddPaymentInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Read lazily, so that hosts and tests can supply the value through any configuration source.
        // Never committed: set ConnectionStrings__PaymentDatabase in the environment or user secrets.
        services.AddOptions<PaymentDatabaseOptions>()
            .Configure(options => options.ConnectionString = configuration.GetConnectionString(PaymentDatabaseOptions.ConnectionStringName))
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.ConnectionString),
                $"ConnectionStrings:{PaymentDatabaseOptions.ConnectionStringName} is required.")
            .ValidateOnStart();

        services.AddDbContext<PaymentDbContext>((provider, options) =>
            options.UseSqlServer(provider.GetRequiredService<IOptions<PaymentDatabaseOptions>>().Value.ConnectionString));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPaymentWriteGate, PaymentWriteGate>();
        services.AddScoped<IPaymentQueries, PaymentQueries>();
        services.AddScoped<PaymentDatabaseHealthCheck>();

        services.AddOptions<PaymentSettings>()
            .Bind(configuration.GetSection(PaymentSettings.SectionName))
            .Validate(settings => !settings.Validate().Any(), $"{PaymentSettings.SectionName} is invalid: see PAYMENT_OPERATIONS.md section 2 for the allowed values.")
            .ValidateOnStart();
        services.AddSingleton(provider => provider.GetRequiredService<IOptions<PaymentSettings>>().Value);

        // The provider (ADR-034 section 4): an explicit kind, and the simulator is refused in Production.
        services.AddOptions<PaymentProviderOptions>()
            .Bind(configuration.GetSection(PaymentProviderOptions.SectionName))
            .Validate<IHostEnvironment>(
                (options, environment) => !options.Validate(environment.IsProduction()).Any(),
                $"{PaymentProviderOptions.SectionName} is invalid: the kind is required, the simulated provider is refused in Production (PAYMENT_OPERATIONS.md section 2).")
            .ValidateOnStart();
        services.AddSingleton<IPaymentProvider, SimulatedPaymentProvider>();

        // The payment worker on every instance (ADR-034 section 7); multi-instance safe without a leader.
        services.AddOptions<PaymentWorkerOptions>()
            .Bind(configuration.GetSection(PaymentWorkerOptions.SectionName))
            .Validate(settings => !settings.Validate().Any(), $"{PaymentWorkerOptions.SectionName} is invalid: see PAYMENT_OPERATIONS.md section 2 for the allowed values.")
            .ValidateOnStart();
        services.AddSingleton<PaymentClaimStore>();
        services.AddSingleton<PaymentWorkerState>();
        services.AddSingleton<PaymentsHealthCheck>();
        services.AddHostedService<PaymentWorker>();

        // The outbox settings, the topic of every new row, and the relay that publishes committed rows to Kafka
        // (ADR-023 sections 5 and 6, ADR-036 section 1), from the shared block.
        services.AddSqlServerOutboxRelay<PaymentDbContext>(
            configuration,
            PaymentOutbox.Profile,
            provider => provider.GetRequiredService<IOptions<PaymentDatabaseOptions>>().Value.ConnectionString);

        // Order's closures and confirmations through the inbox (ADR-036 section 5), on the relay's broker settings.
        // Without a broker in Development it is disabled; payments still stop at payBy.
        services.AddInboxEventHandler<PaymentDbContext, OrderCancelledHandler>(PaymentConsumer.Profile);
        services.AddInboxEventHandler<PaymentDbContext, OrderExpiredHandler>(PaymentConsumer.Profile);
        services.AddInboxEventHandler<PaymentDbContext, OrderConfirmedHandler>(PaymentConsumer.Profile);
        services.AddSqlServerInboxConsumer<PaymentDbContext>(configuration, PaymentConsumer.Profile);
        return services;
    }
}

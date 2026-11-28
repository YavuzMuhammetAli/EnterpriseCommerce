using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Application.Orders;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Order.Infrastructure;

/// <summary>
/// Registers the Infrastructure-layer implementations: the service's own SQL Server persistence and the transactional
/// outbox with its relay (ADR-031, ADR-033).
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddOrderInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Read lazily, so that hosts and tests can supply the value through any configuration source.
        // Never committed: set ConnectionStrings__OrderDatabase in the environment or user secrets.
        services.AddOptions<OrderDatabaseOptions>()
            .Configure(options => options.ConnectionString = configuration.GetConnectionString(OrderDatabaseOptions.ConnectionStringName))
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.ConnectionString),
                $"ConnectionStrings:{OrderDatabaseOptions.ConnectionStringName} is required.")
            .ValidateOnStart();

        services.AddDbContext<OrderDbContext>((provider, options) =>
            options.UseSqlServer(provider.GetRequiredService<IOptions<OrderDatabaseOptions>>().Value.ConnectionString));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IOrderWriteGate, OrderWriteGate>();
        services.AddScoped<IOrderQueries, OrderQueries>();
        services.AddScoped<OrderDatabaseHealthCheck>();

        // The outbox settings, the topic of every new row, and the relay that publishes committed rows to Kafka
        // (ADR-023 sections 5 and 6, ADR-033 section 3), from the shared block.
        services.AddSqlServerOutboxRelay<OrderDbContext>(
            configuration,
            OrderOutbox.Profile,
            provider => provider.GetRequiredService<IOptions<OrderDatabaseOptions>>().Value.ConnectionString);
        return services;
    }
}

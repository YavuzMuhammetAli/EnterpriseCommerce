using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Fulfillment.Infrastructure;

/// <summary>
/// Registers the Infrastructure-layer implementations: the service's own SQL Server persistence (ADR-037). The outbox
/// relay, the order consumer and the intake worker are registered by the messaging milestone (ADR-038, ADR-039).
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
        return services;
    }
}

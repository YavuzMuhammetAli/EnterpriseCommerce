using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.Infrastructure;

/// <summary>
/// Registers the Infrastructure-layer implementations: the service's own SQL Server persistence (ADR-040). The delivery
/// worker, the email adapter, the service clients and the inbox consumers arrive in M3 to M5.
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddNotificationInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Read lazily, so that hosts and tests can supply the value through any configuration source.
        // Never committed: set ConnectionStrings__NotificationDatabase in the environment or user secrets.
        services.AddOptions<NotificationDatabaseOptions>()
            .Configure(options => options.ConnectionString = configuration.GetConnectionString(NotificationDatabaseOptions.ConnectionStringName))
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.ConnectionString),
                $"ConnectionStrings:{NotificationDatabaseOptions.ConnectionStringName} is required.")
            .ValidateOnStart();

        services.AddDbContext<NotificationDbContext>((provider, options) =>
            options.UseSqlServer(provider.GetRequiredService<IOptions<NotificationDatabaseOptions>>().Value.ConnectionString));

        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<NotificationDatabaseHealthCheck>();
        return services;
    }
}

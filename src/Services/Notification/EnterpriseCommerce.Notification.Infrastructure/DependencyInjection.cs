using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.Infrastructure;

/// <summary>
/// Registers the Infrastructure-layer implementations: the service's own SQL Server persistence (ADR-040), the stores behind
/// the Application ports, the encryption of security-email content (ADR-042) and the delivery worker (ADR-040 section 4).
/// The email adapter, the service clients and the inbox consumers arrive in M4 and M5.
/// </summary>
/// <remarks>
/// The host must register Data Protection with a persisted, shared key ring (<c>AddDataProtection</c>): the content protector
/// only uses it. An adapter that M4 or M5 adds registers itself <b>before</b> <see cref="AddDeliveryPorts" /> runs, which
/// registers the "not configured" fallbacks with <c>TryAdd</c>, and declares its outbound timeout as an
/// <see cref="OutboundTimeoutDeclaration" /> so the lease is validated against it.
/// </remarks>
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

        services.AddScoped<IDatabaseClock, DatabaseClock>();
        services.AddScoped<INotificationWorkStore, NotificationWorkStore>();
        services.AddScoped<ISecurityEmailStore, SecurityEmailStore>();
        services.AddScoped<INotificationStagingStore, NotificationStagingStore>();
        services.AddScoped<INotificationQueryStore, NotificationQueryStore>();
        services.AddScoped<IPreferenceStore, NotificationPreferenceStore>();
        services.AddSingleton<ISecurityContentProtector, DataProtectionSecurityContentProtector>();

        AddDeliveryWorker(services, configuration);
        AddDeliveryPorts(services);
        return services;
    }

    private static void AddDeliveryWorker(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<NotificationDeliveryOptions>()
            .Bind(configuration.GetSection(NotificationDeliveryOptions.SectionName))
            .Validate<IEnumerable<OutboundTimeoutDeclaration>>(
                (options, declarations) => !options.Validate(declarations).Any(),
                $"{NotificationDeliveryOptions.SectionName} is invalid: the values are bounded, and the lease must be at least {NotificationDeliveryOptions.LeaseToTimeoutRatio} times every outbound timeout.")
            .ValidateOnStart();
        services.AddSingleton<DeliveryClaimStore>();
        services.AddSingleton<DeliveryWorkerState>();
        services.AddSingleton<DeliveryWakeSignal>();
        services.AddSingleton<IDeliveryWakeSignal>(provider => provider.GetRequiredService<DeliveryWakeSignal>());
        services.AddSingleton<DeliveryRunner>();
        services.AddSingleton<DeliveryHealthCheck>();
        services.AddHostedService<DeliveryWorker>();
    }

    /// <summary>
    /// The ports M4 and M5 implement, as refusing fallbacks (see <see cref="NotConfiguredEmailSender" />): the host starts and
    /// no notification is ever reported as sent without a real adapter.
    /// </summary>
    private static void AddDeliveryPorts(IServiceCollection services)
    {
        services.TryAddSingleton<IEmailSender, NotConfiguredEmailSender>();
        services.TryAddSingleton<ITemplateRenderer, NotConfiguredTemplateRenderer>();
        services.TryAddSingleton<IOrderNotificationContextClient, NotConfiguredOrderContextClient>();
        services.TryAddSingleton<IRecipientAddressResolver, NotConfiguredAddressResolver>();
        services.TryAddSingleton<IMerchantRecipientDirectory, NotConfiguredMerchantDirectory>();
    }
}

using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure.Email;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.Infrastructure.Rendering;
using EnterpriseCommerce.Notification.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.Infrastructure;

/// <summary>
/// Registers the Infrastructure-layer implementations: the service's own SQL Server persistence (ADR-040), the stores behind
/// the Application ports, the encryption of security-email content (ADR-042), the delivery worker (ADR-040 section 4), the
/// email provider and the template renderer (ADR-041, ADR-040 section 9). The service clients and the inbox consumers arrive in M5.
/// </summary>
/// <remarks>
/// The host must register Data Protection with a persisted, shared key ring (<c>AddDataProtection</c>): the content protector
/// only uses it. An adapter registered <b>before</b> this method runs (a test double) wins: the ports are registered with
/// <c>TryAdd</c>. An adapter declares its outbound timeout as an <see cref="OutboundTimeoutDeclaration" />, so the lease is
/// validated against it.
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

        AddEmail(services, configuration);
        AddDeliveryWorker(services, configuration);
        AddDeliveryPorts(services);
        return services;
    }

    /// <summary>
    /// The email settings, validated at startup (a host that cannot send safely refuses to start, ADR-041 section 6), and the
    /// SMTP timeout declared for the lease rule. With no provider (Development only) the declaration is zero: no constraint.
    /// </summary>
    private static void AddEmail(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<EmailOptions>().Bind(configuration.GetSection(EmailOptions.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<EmailOptions>, EmailOptionsValidator>();
        services.AddSingleton<EmailConfiguration>();
        services.AddSingleton(provider => new OutboundTimeoutDeclaration("smtp", provider.GetRequiredService<EmailConfiguration>().Settings?.Timeout ?? TimeSpan.Zero));
        services.AddScoped<EmailConfigurationHealthCheck>();

        services.AddOptions<TemplateOptions>()
            .Bind(configuration.GetSection(TemplateOptions.SectionName))
            .Validate(
                options => TemplateRenderer.Cultures.Contains(options.DefaultCulture, StringComparer.Ordinal),
                $"{TemplateOptions.SectionName}:DefaultCulture must be one of {string.Join(", ", TemplateRenderer.Cultures)}.")
            .ValidateOnStart();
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
    /// The delivery ports. The email sender is the SMTP adapter when a provider is configured, and otherwise (Development only,
    /// the options are validated) the refusing <see cref="NotConfiguredEmailSender" />; the renderer is the real one. The service
    /// clients M5 implements are still refusing fallbacks: no notification is ever reported as sent without a real adapter.
    /// </summary>
    private static void AddDeliveryPorts(IServiceCollection services)
    {
        services.TryAddSingleton<IEmailSender>(provider =>
            provider.GetRequiredService<EmailConfiguration>().Settings is { } settings
                ? new SmtpEmailSender(settings, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<SmtpEmailSender>>())
                : new NotConfiguredEmailSender());
        services.TryAddSingleton<ITemplateRenderer>(provider => new TemplateRenderer(provider.GetRequiredService<IOptions<TemplateOptions>>().Value.DefaultCulture));
        services.TryAddSingleton<IOrderNotificationContextClient, NotConfiguredOrderContextClient>();
        services.TryAddSingleton<IRecipientAddressResolver, NotConfiguredAddressResolver>();
        services.TryAddSingleton<IMerchantRecipientDirectory, NotConfiguredMerchantDirectory>();
    }
}

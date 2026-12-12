using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure.Email;
using EnterpriseCommerce.Notification.Infrastructure.Messaging;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.Infrastructure.Rendering;
using EnterpriseCommerce.Notification.Infrastructure.Security;
using EnterpriseCommerce.Notification.Infrastructure.ServiceClients;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.Infrastructure;

/// <summary>
/// Registers the Infrastructure-layer implementations: the service's own SQL Server persistence (ADR-040), the stores behind
/// the Application ports, the encryption of security-email content (ADR-042), the delivery worker (ADR-040 section 4), the
/// email provider and the template renderer (ADR-041, ADR-040 section 9), the three service clients that resolve a recipient
/// (ADR-043) and the three inbox consumers of the order, payment and fulfillment events (ADR-044).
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
        AddServiceClients(services, configuration);
        AddConsumers(services, configuration);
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
    /// the options are validated) the refusing <see cref="NotConfiguredEmailSender" />; the renderer is the real one.
    /// </summary>
    private static void AddDeliveryPorts(IServiceCollection services)
    {
        services.TryAddSingleton<IEmailSender>(provider =>
            provider.GetRequiredService<EmailConfiguration>().Settings is { } settings
                ? new SmtpEmailSender(settings, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<SmtpEmailSender>>())
                : new NotConfiguredEmailSender());
        services.TryAddSingleton<ITemplateRenderer>(provider => new TemplateRenderer(provider.GetRequiredService<IOptions<TemplateOptions>>().Value.DefaultCulture));
    }

    /// <summary>
    /// The service client of Notification at Identity and the three clients that resolve a recipient (ADR-043): Order's
    /// context, Tenant &amp; Merchant's recipients and Identity's address. Each is the real client only when its endpoint and the
    /// service client are configured; otherwise (Development only, the options are validated) the refusing adapter stays, so
    /// no notification is ever reported as sent without a real recipient. A test double registered earlier wins (<c>TryAdd</c>).
    /// Each client declares its worst-case call (the token request and the call, twice for the renewal after a <c>401</c>) to
    /// the lease rule of the delivery options.
    /// </summary>
    private static void AddServiceClients(IServiceCollection services, IConfiguration configuration)
    {
        bool ServiceClientSpecified() => (configuration.GetSection(ServiceClientOptions.SectionName).Get<ServiceClientOptions>() ?? new ServiceClientOptions()).IsSpecified;

        services.AddOptions<ServiceClientOptions>()
            .Bind(configuration.GetSection(ServiceClientOptions.SectionName))
            .PostConfigure(options => options.Issuer ??= Uri.TryCreate(configuration["Notification:Authentication:Issuer"], UriKind.Absolute, out var issuer) ? issuer : null)
            .Validate<IHostEnvironment>(
                (options, environment) => !options.Validate(environment.IsDevelopment()).Any(),
                $"{ServiceClientOptions.SectionName} is invalid (ADR-043): the token endpoint, the issuer, the private key file and the timeout are required outside Development, over HTTPS.")
            .ValidateOnStart();
        AddEndpoint<OrderContextOptions>(services, configuration, OrderContextOptions.Section, ServiceClientSpecified);
        AddEndpoint<MerchantRecipientsOptions>(services, configuration, MerchantRecipientsOptions.Section, ServiceClientSpecified);
        AddEndpoint<RecipientAddressOptions>(services, configuration, RecipientAddressOptions.Section, ServiceClientSpecified);

        services.AddSingleton<NotificationServiceTokenProvider>();
        services.AddHttpClient(NotificationServiceTokenProvider.HttpClientName, (provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<ServiceClientOptions>>().Value.Timeout);
        services.AddHttpClient<OrderNotificationContextClient>((provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<OrderContextOptions>>().Value.Timeout);
        services.AddHttpClient<MerchantRecipientDirectory>((provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<MerchantRecipientsOptions>>().Value.Timeout);
        services.AddHttpClient<RecipientAddressResolver>((provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<RecipientAddressOptions>>().Value.Timeout);

        services.AddSingleton(provider => Declare<OrderContextOptions>(provider, "order-context"));
        services.AddSingleton(provider => Declare<MerchantRecipientsOptions>(provider, "merchant-recipients"));
        services.AddSingleton(provider => Declare<RecipientAddressOptions>(provider, "recipient-address"));

        services.TryAddTransient<IOrderNotificationContextClient>(provider => Active<OrderContextOptions>(provider)
            ? provider.GetRequiredService<OrderNotificationContextClient>()
            : new NotConfiguredOrderContextClient());
        services.TryAddTransient<IMerchantRecipientDirectory>(provider => Active<MerchantRecipientsOptions>(provider)
            ? provider.GetRequiredService<MerchantRecipientDirectory>()
            : new NotConfiguredMerchantDirectory());
        services.TryAddTransient<IRecipientAddressResolver>(provider => Active<RecipientAddressOptions>(provider)
            ? provider.GetRequiredService<RecipientAddressResolver>()
            : new NotConfiguredAddressResolver());
    }

    private static void AddEndpoint<TOptions>(IServiceCollection services, IConfiguration configuration, string section, Func<bool> serviceClientSpecified)
        where TOptions : ServiceEndpointOptions
    {
        services.AddOptions<TOptions>()
            .Bind(configuration.GetSection(section))
            .Validate<IHostEnvironment>(
                (options, environment) => !options.Validate(environment.IsDevelopment(), serviceClientSpecified()).Any(),
                $"{section} is invalid (ADR-043): BaseAddress is required outside Development, over HTTPS, absolute and ending with '/'; Timeout 100 milliseconds to 30 seconds.")
            .ValidateOnStart();
    }

    private static bool Active<TOptions>(IServiceProvider provider)
        where TOptions : ServiceEndpointOptions =>
        provider.GetRequiredService<IOptions<TOptions>>().Value.IsSpecified && provider.GetRequiredService<IOptions<ServiceClientOptions>>().Value.IsSpecified;

    /// <summary>The worst-case time of one call of a client: the token request and the call, twice (the renewal after a <c>401</c>). Zero while unconfigured.</summary>
    private static OutboundTimeoutDeclaration Declare<TOptions>(IServiceProvider provider, string name)
        where TOptions : ServiceEndpointOptions =>
        new(
            name,
            Active<TOptions>(provider)
                ? 2 * (provider.GetRequiredService<IOptions<ServiceClientOptions>>().Value.Timeout + provider.GetRequiredService<IOptions<TOptions>>().Value.Timeout)
                : TimeSpan.Zero);

    /// <summary>
    /// The three inbox consumers (ADR-044 section 1). <c>KafkaOptions</c> are bound here from <c>Notification:Kafka</c>: the
    /// consumers resolve the unnamed options that only an outbox relay binds, and Notification publishes nothing, so without
    /// this every consumer would stay silently disabled. The validation is the options' own: without a broker in Development the
    /// consumers are disabled; outside Development a broker and mutual TLS are required.
    /// </summary>
    private static void AddConsumers(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<KafkaOptions>()
            .Bind(configuration.GetSection(NotificationConsumers.KafkaSection))
            .Validate<IHostEnvironment>(
                (options, environment) => !options.Validate(environment.IsDevelopment()).Any(),
                $"{NotificationConsumers.KafkaSection} is invalid (ADR-023 section 6): BootstrapServers is required outside Development, with SecurityProtocol Ssl and a client certificate and key; MessageTimeout 1 second to 5 minutes; every named file must exist.")
            .ValidateOnStart();

        services.AddInboxEventHandler<NotificationDbContext, OrderConfirmedHandler>(NotificationConsumers.Orders);
        services.AddInboxEventHandler<NotificationDbContext, OrderExpiredHandler>(NotificationConsumers.Orders);
        services.AddSqlServerInboxConsumer<NotificationDbContext>(configuration, NotificationConsumers.Orders);

        services.AddInboxEventHandler<NotificationDbContext, PaymentFailedHandler>(NotificationConsumers.Payments);
        services.AddSqlServerInboxConsumer<NotificationDbContext>(configuration, NotificationConsumers.Payments);

        services.AddInboxEventHandler<NotificationDbContext, ShipmentDispatchedHandler>(NotificationConsumers.Fulfillments);
        services.AddInboxEventHandler<NotificationDbContext, FulfillmentDeliveredHandler>(NotificationConsumers.Fulfillments);
        services.AddInboxEventHandler<NotificationDbContext, FulfillmentCancelledHandler>(NotificationConsumers.Fulfillments);
        services.AddSqlServerInboxConsumer<NotificationDbContext>(configuration, NotificationConsumers.Fulfillments);
    }
}

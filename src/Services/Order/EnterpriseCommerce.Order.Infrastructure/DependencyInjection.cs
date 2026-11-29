using EnterpriseCommerce.BuildingBlocks.Messaging;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Application.Orders;
using EnterpriseCommerce.Order.Infrastructure.Checkout;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using EnterpriseCommerce.Order.Infrastructure.ServiceClients;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Order.Infrastructure;

/// <summary>
/// Registers the Infrastructure-layer implementations: the service's own SQL Server persistence, the transactional
/// outbox with its relay, the checkout settings, and the clients of Cart, Catalog and Inventory (ADR-031 to ADR-033).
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

        services.AddOptions<CheckoutSettings>()
            .Bind(configuration.GetSection(CheckoutSettings.SectionName))
            .Validate(settings => !settings.Validate().Any(), $"{CheckoutSettings.SectionName} is invalid: see ORDER_OPERATIONS.md section 2 for the allowed values.")
            .ValidateOnStart();
        services.AddSingleton(provider => provider.GetRequiredService<IOptions<CheckoutSettings>>().Value);

        // The saga worker on every instance (ADR-031 section 7); multi-instance safe without a leader.
        services.AddOptions<CheckoutWorkerOptions>()
            .Bind(configuration.GetSection(CheckoutWorkerOptions.SectionName))
            .Validate(settings => !settings.Validate().Any(), $"{CheckoutWorkerOptions.SectionName} is invalid: see ORDER_OPERATIONS.md section 2 for the allowed values.")
            .ValidateOnStart();
        services.AddSingleton<SagaClaimStore>();
        services.AddSingleton<CheckoutWorkerState>();
        services.AddSingleton<CheckoutHealthCheck>();
        services.AddHostedService<CheckoutSagaWorker>();

        // The outbox settings, the topic of every new row, and the relay that publishes committed rows to Kafka
        // (ADR-023 sections 5 and 6, ADR-033 section 3), from the shared block.
        services.AddSqlServerOutboxRelay<OrderDbContext>(
            configuration,
            OrderOutbox.Profile,
            provider => provider.GetRequiredService<IOptions<OrderDatabaseOptions>>().Value.ConnectionString);

        // The first consumer (ADR-033 sections 4 to 6): Inventory's ReservationExpired through the inbox, on the relay's
        // broker settings. Without a broker in Development it is disabled; checkout and reads never need it.
        services.AddInboxEventHandler<OrderDbContext, ReservationExpiredHandler>(OrderConsumer.Profile);
        services.AddSqlServerInboxConsumer<OrderDbContext>(configuration, OrderConsumer.Profile);

        // The second consumer (ADR-036 section 5): Payment's results. Without a broker in Development it is disabled; the
        // payment deadline still ends every order.
        services.AddInboxEventHandler<OrderDbContext, PaymentSucceededHandler>(OrderPaymentConsumer.Profile);
        services.AddInboxEventHandler<OrderDbContext, PaymentFailedHandler>(OrderPaymentConsumer.Profile);
        services.AddSqlServerInboxConsumer<OrderDbContext>(configuration, OrderPaymentConsumer.Profile);

        AddServiceClients(services, configuration);
        return services;
    }

    /// <summary>
    /// The <c>svc-order</c> client and the services it calls: Cart's checkout hand-off (ADR-032), Inventory's
    /// reservations and Payment's payment creation (ADR-035), with a service token, and Catalog's anonymous public read. Outside Development every address
    /// and the client are required; in Development an unconfigured call fails closed (a checkout answers 503, or the saga
    /// retries).
    /// </summary>
    private static void AddServiceClients(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ServiceClientOptions>()
            .Bind(configuration.GetSection(ServiceClientOptions.SectionName))
            .PostConfigure(options => options.Issuer ??= Uri.TryCreate(configuration["Order:Authentication:Issuer"], UriKind.Absolute, out var issuer) ? issuer : null)
            .Validate<IHostEnvironment>(
                (options, environment) => !options.Validate(environment.IsDevelopment()).Any(),
                $"{ServiceClientOptions.SectionName} is invalid (ADR-031 section 9): see ORDER_OPERATIONS.md section 2 for the required values.")
            .ValidateOnStart();
        AddEndpointOptions<CartEndpointOptions>(services, configuration, CartEndpointOptions.Section);
        AddEndpointOptions<InventoryEndpointOptions>(services, configuration, InventoryEndpointOptions.Section);
        AddEndpointOptions<PaymentEndpointOptions>(services, configuration, PaymentEndpointOptions.Section);
        AddEndpointOptions<CatalogEndpointOptions>(services, configuration, CatalogEndpointOptions.Section, options => options.MaxResponseBytes is >= 64 * 1024 and <= 8 * 1024 * 1024);

        services.AddSingleton<OrderServiceTokenProvider>();
        services.AddHttpClient(OrderServiceTokenProvider.HttpClientName, (provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<ServiceClientOptions>>().Value.Timeout);
        services.AddHttpClient<ICartCheckoutClient, CartCheckoutClient>((provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<CartEndpointOptions>>().Value.Timeout);
        services.AddHttpClient<IInventoryReservationClient, InventoryReservationClient>((provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<InventoryEndpointOptions>>().Value.Timeout);
        services.AddHttpClient<IPaymentClient, PaymentClient>((provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptions<PaymentEndpointOptions>>().Value.Timeout);
        services.AddHttpClient<ICatalogProductReader, CatalogProductReader>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<CatalogEndpointOptions>>().Value;
            client.Timeout = options.Timeout;
            client.MaxResponseContentBufferSize = options.MaxResponseBytes;
        });
    }

    private static void AddEndpointOptions<TOptions>(IServiceCollection services, IConfiguration configuration, string section, Func<TOptions, bool>? extra = null)
        where TOptions : ServiceEndpointOptions =>
        services.AddOptions<TOptions>()
            .Bind(configuration.GetSection(section))
            // The service client's own section, unvalidated: its errors are reported by its own validation, and every
            // endpoint's errors are reported too, instead of the first failing options hiding the others.
            .Validate<IHostEnvironment>(
                (options, environment) => !options.Validate(
                    environment.IsDevelopment(),
                    (configuration.GetSection(ServiceClientOptions.SectionName).Get<ServiceClientOptions>() ?? new ServiceClientOptions()).IsSpecified).Any()
                    && (extra?.Invoke(options) ?? true),
                $"{section} is invalid (ADR-031): see ORDER_OPERATIONS.md section 2 for the required values.")
            .ValidateOnStart();
}

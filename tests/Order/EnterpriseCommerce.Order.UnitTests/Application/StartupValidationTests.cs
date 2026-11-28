using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Order.UnitTests.Application;

/// <summary>
/// The host refuses to start without what it needs (ORDER_OPERATIONS.md section 2), and accepts the documented
/// Development defaults. Validated on a service collection, without a web host.
/// </summary>
public sealed class StartupValidationTests
{
    private static readonly Dictionary<string, string?> Production = new()
    {
        ["ConnectionStrings:OrderDatabase"] = "Server=sql;Database=order",
        ["Order:Authentication:Issuer"] = "https://identity.example/",
        ["Order:ServiceClient:TokenEndpoint"] = "https://identity.example/connect/token",
        ["Order:ServiceClient:PrivateKeyPath"] = "/run/secrets/svc-order.pem",
        ["Order:Cart:BaseAddress"] = "https://cart.internal/",
        ["Order:Catalog:BaseAddress"] = "https://catalog.internal/",
        ["Order:Inventory:BaseAddress"] = "https://inventory.internal/",
        ["Order:Kafka:BootstrapServers"] = "kafka:9093",
        ["Order:Kafka:SecurityProtocol"] = "Ssl",
    };

    [Fact]
    public void Development_StartsWithOnlyTheDatabase()
    {
        Validate("Development", new() { ["ConnectionStrings:OrderDatabase"] = "Server=sql;Database=order" });
    }

    [Theory]
    [InlineData("Order:ServiceClient:TokenEndpoint")]
    [InlineData("Order:Cart:BaseAddress")]
    [InlineData("Order:Catalog:BaseAddress")]
    [InlineData("Order:Inventory:BaseAddress")]
    public void OutsideDevelopment_EveryDependencyIsRequired(string missing)
    {
        var settings = new Dictionary<string, string?>(Production) { [missing] = null };
        if (missing == "Order:ServiceClient:TokenEndpoint")
        {
            settings["Order:ServiceClient:PrivateKeyPath"] = null;
        }

        AssertRefused(() => Validate("Production", settings, skipKafka: true));
    }

    [Theory]
    [InlineData("Order:Cart:BaseAddress", "http://cart.internal/")]
    [InlineData("Order:Inventory:BaseAddress", "https://inventory.internal/no-slash")]
    [InlineData("Order:ServiceClient:ClientId", "order")]
    [InlineData("Order:Checkout:PaymentWindow", "02:00:00")]
    [InlineData("Order:Checkout:PaymentWindow", "00:15:00.5")]
    [InlineData("Order:Saga:BatchSize", "0")]
    public void AnInvalidValue_StopsTheHost(string key, string value)
    {
        AssertRefused(() => Validate("Production", new Dictionary<string, string?>(Production) { [key] = value }, skipKafka: true));
    }

    [Fact]
    public void TheCheckoutDefaults_AreTheAdrs()
    {
        var settings = new CheckoutSettings();

        Assert.Equal((TimeSpan.FromMinutes(15), 900, TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(30), 4), (settings.PaymentWindow, settings.ReservationLifetimeSeconds, settings.ReservationTimeout, settings.ExpiryGrace, settings.CatalogParallelism));
        Assert.Empty(settings.Validate());
    }

    /// <summary>One or more options refused, each with its own validation error (several settings can fail together).</summary>
    private static void AssertRefused(Action validate)
    {
        var exception = Assert.ThrowsAny<Exception>(validate);
        var failures = exception is AggregateException aggregate ? aggregate.InnerExceptions : [exception];
        Assert.All(failures, failure => Assert.IsType<OptionsValidationException>(failure));
    }

    private static void Validate(string environment, Dictionary<string, string?> settings, bool skipKafka = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new TestEnvironment(environment));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddOrderInfrastructure(configuration);
        if (skipKafka)
        {
            // The Kafka certificate files of a real deployment do not exist here; the messaging block's own tests cover them.
            services.RemoveAll<IConfigureOptions<EnterpriseCommerce.BuildingBlocks.Messaging.KafkaOptions>>();
            services.RemoveAll<IValidateOptions<EnterpriseCommerce.BuildingBlocks.Messaging.KafkaOptions>>();
        }

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "EnterpriseCommerce.Order.Api";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

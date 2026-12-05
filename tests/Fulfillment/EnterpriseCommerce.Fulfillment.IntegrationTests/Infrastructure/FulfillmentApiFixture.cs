using System.Security.Cryptography;
using EnterpriseCommerce.Fulfillment.Infrastructure.Processing;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Serilog.Core;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

/// <summary>
/// The real Fulfillment host on its own throwaway SQL Server database, with <see cref="StubOrder"/> behind every HTTP
/// client (Identity's token endpoint for <c>svc-fulfillment</c> and Order's fulfillment snapshot). The intake worker is
/// off: tests run its cycles explicitly with <see cref="RunIntakesAsync"/>, so every step is deterministic. Kafka is not
/// configured, so the relay and the consumer are disabled. A host without a reachable database
/// (<see cref="CreateFactory"/> with <c>databaseConnection</c>) answers the unreachable cases.
/// </summary>
public class FulfillmentApiFixture : IAsyncLifetime
{
    /// <summary>A connection string to nothing: refused at once, so the unreachable-database cases stay fast.</summary>
    public const string UnreachableConnection = "Server=tcp:127.0.0.1,1;Connect Timeout=1;TrustServerCertificate=true";

    public const string Issuer = "https://identity.test/";

    private readonly Lazy<WebApplicationFactory<Program>> _factory;
    private readonly string _keyPath = Path.Combine(Path.GetTempPath(), $"ec-fulfillment-test-{Guid.NewGuid():N}.pem");

    public FulfillmentApiFixture()
    {
        _factory = new(() => CreateFactory(), LazyThreadSafetyMode.ExecutionAndPublication);
        using var rsa = RSA.Create(2048);
        File.WriteAllText(_keyPath, rsa.ExportPkcs8PrivateKeyPem());
    }

    public SqlServerTestDatabase Database { get; } = new();

    public StubOrder Order { get; } = new();

    public TestTokenIssuer Tokens { get; } = new();

    public CapturedLogs Logs { get; } = new();

    public WebApplicationFactory<Program> Factory => _factory.Value;

    public virtual void RequireAvailable() => Database.RequireAvailable();

    public virtual async ValueTask InitializeAsync() => await Database.InitializeAsync();

    public virtual async ValueTask DisposeAsync()
    {
        if (_factory.IsValueCreated)
        {
            await _factory.Value.DisposeAsync();
        }

        await Database.DisposeAsync();
        Order.Dispose();
        Tokens.Dispose();
        File.Delete(_keyPath);
        GC.SuppressFinalize(this);
    }

    /// <summary>A host with the fixture settings; <paramref name="configure"/> may override any of them.</summary>
    public WebApplicationFactory<Program> CreateFactory(string? databaseConnection = null, Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Fulfillment:Authentication:Issuer", Issuer);
            builder.UseSetting(
                "ConnectionStrings:FulfillmentDatabase",
                databaseConnection ?? (Database.ConnectionString.Length > 0 ? Database.ConnectionString : UnreachableConnection));
            builder.UseSetting("Fulfillment:Database:ApplyMigrationsAtStartup", "false");
            builder.UseSetting("Fulfillment:ServiceClient:TokenEndpoint", StubOrder.TokenEndpoint.AbsoluteUri);
            builder.UseSetting("Fulfillment:ServiceClient:PrivateKeyPath", _keyPath);
            builder.UseSetting("Fulfillment:OrderSnapshots:BaseAddress", StubOrder.OrderAddress.AbsoluteUri);
            builder.UseSetting("Fulfillment:MembershipVerification:BaseAddress", StubOrder.TenantMerchantAddress.AbsoluteUri);
            builder.UseSetting("Fulfillment:Intake:Enabled", "false");
            configure?.Invoke(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILogEventSink>(Logs);
                foreach (var scheme in new[] { "merchant", "customer" })
                {
                    services.Configure<JwtBearerOptions>(scheme, options => options.BackchannelHttpHandler = Tokens.CreateBackChannel());
                }

                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new NonDisposingHandler(Order)));
            });
        });

    /// <summary>A merchant-portal user token for <paramref name="subject"/> (audience <c>ec-merchant</c>).</summary>
    public string MerchantToken(string subject) => Tokens.CreateToken(TokenSpec.User(subject));

    /// <summary>A storefront customer token for <paramref name="subject"/> (audience <c>ec-storefront</c>).</summary>
    public string CustomerToken(string subject) => Tokens.CreateToken(TokenSpec.Customer(subject));

    /// <summary>A new tenant whose owner, admin and staff members are known to the stub Tenant &amp; Merchant.</summary>
    public Guid NewTenant(out string owner, out string admin, out string staff)
    {
        var tenantId = Guid.CreateVersion7();
        owner = $"owner-{tenantId:N}";
        admin = $"admin-{tenantId:N}";
        staff = $"staff-{tenantId:N}";
        Order.SetMember(tenantId, owner, "MerchantOwner");
        Order.SetMember(tenantId, admin, "MerchantAdmin");
        Order.SetMember(tenantId, staff, "MerchantStaff");
        return tenantId;
    }

    /// <summary>
    /// One worker cycle of <paramref name="factory"/> (default: the fixture's host): claims every due intake of the
    /// database and processes it, as the hosted worker does. Returns how many intakes it claimed.
    /// </summary>
    public Task<int> RunIntakesAsync(WebApplicationFactory<Program>? factory = null) =>
        (factory ?? Factory).Services.GetRequiredService<IntakeRunner>().RunOnceAsync(TestContext.Current.CancellationToken);

    /// <summary>Lets the HTTP client factory rotate handlers without disposing the shared stub.</summary>
    private sealed class NonDisposingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing)
        {
        }
    }
}

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;

namespace EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

/// <summary>
/// The real Notification host on its own throwaway SQL Server database. A host without a reachable database
/// (<see cref="CreateFactory"/> with <c>databaseConnection</c>) answers the unreachable cases.
/// </summary>
public class NotificationApiFixture : IAsyncLifetime
{
    /// <summary>A connection string to nothing: refused at once, so the unreachable-database cases stay fast.</summary>
    public const string UnreachableConnection = "Server=tcp:127.0.0.1,1;Connect Timeout=1;TrustServerCertificate=true";

    public const string Issuer = "https://identity.test/";

    private readonly Lazy<WebApplicationFactory<Program>> _factory;

    public NotificationApiFixture()
    {
        _factory = new(() => CreateFactory(), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public SqlServerTestDatabase Database { get; } = new();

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
        Tokens.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>A host with the fixture settings; <paramref name="configure"/> may override any of them.</summary>
    public WebApplicationFactory<Program> CreateFactory(string? databaseConnection = null, Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Notification:Authentication:Issuer", Issuer);
            builder.UseSetting(
                "ConnectionStrings:NotificationDatabase",
                databaseConnection ?? (Database.ConnectionString.Length > 0 ? Database.ConnectionString : UnreachableConnection));
            builder.UseSetting("Notification:Database:ApplyMigrationsAtStartup", "false");
            configure?.Invoke(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILogEventSink>(Logs);
                foreach (var scheme in new[] { "customer", "merchant", "service" })
                {
                    services.Configure<JwtBearerOptions>(scheme, options => options.BackchannelHttpHandler = Tokens.CreateBackChannel());
                }
            });
        });

    /// <summary>A storefront customer token for <paramref name="subject"/> (audience <c>ec-storefront</c>).</summary>
    public string CustomerToken(string subject) => Tokens.CreateToken(TokenSpec.Customer(subject));

    /// <summary>A merchant-portal user token for <paramref name="subject"/> (audience <c>ec-merchant</c>).</summary>
    public string MerchantToken(string subject) => Tokens.CreateToken(TokenSpec.User(subject));
}

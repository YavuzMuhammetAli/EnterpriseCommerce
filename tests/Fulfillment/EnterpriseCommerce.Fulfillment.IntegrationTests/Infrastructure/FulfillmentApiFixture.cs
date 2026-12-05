using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

/// <summary>
/// The real Fulfillment host on its own throwaway SQL Server database. Kafka is not configured. A host without a
/// reachable database (<see cref="CreateFactory"/> with <c>databaseConnection</c>) answers the unreachable cases.
/// </summary>
public class FulfillmentApiFixture : IAsyncLifetime
{
    /// <summary>A connection string to nothing: refused at once, so the unreachable-database cases stay fast.</summary>
    public const string UnreachableConnection = "Server=tcp:127.0.0.1,1;Connect Timeout=1;TrustServerCertificate=true";

    public const string Issuer = "https://identity.test/";

    private readonly Lazy<WebApplicationFactory<Program>> _factory;

    public FulfillmentApiFixture() => _factory = new(() => CreateFactory(), LazyThreadSafetyMode.ExecutionAndPublication);

    public SqlServerTestDatabase Database { get; } = new();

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
            configure?.Invoke(builder);
        });
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Infrastructure.Checkout;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Serilog.Core;

namespace EnterpriseCommerce.Order.IntegrationTests.Infrastructure;

/// <summary>
/// The real Order host on its own throwaway SQL Server database, with <see cref="TestTokenIssuer"/> as the token issuer
/// and <see cref="StubServices"/> behind every HTTP client: Identity's token endpoint for <c>svc-order</c>, and Cart,
/// Catalog and Inventory. The saga worker is off: tests run its cycles explicitly with <see cref="RunSagasAsync"/>, so
/// every recovery step is deterministic. Kafka is not configured, so the relay is disabled and events stay pending.
/// </summary>
public class OrderApiFixture : IAsyncLifetime
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A SQL Server address that refuses at once: the host starts, and every database call fails.</summary>
    public const string UnreachableDatabase = "Server=tcp:127.0.0.1,1;Connect Timeout=1;TrustServerCertificate=true";

    private readonly Lazy<WebApplicationFactory<Program>> _factory;
    private readonly string _keyPath = Path.Combine(Path.GetTempPath(), $"ec-order-test-{Guid.NewGuid():N}.pem");

    public OrderApiFixture()
    {
        _factory = new(() => CreateFactory(), LazyThreadSafetyMode.ExecutionAndPublication);
        using var rsa = RSA.Create(2048);
        File.WriteAllText(_keyPath, rsa.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>The service client the fixture's host allow-lists for the fulfillment snapshot.</summary>
    public const string FulfillmentClient = "svc-fulfillment";

    /// <summary>The service client the fixture's host allow-lists for the notification context.</summary>
    public const string NotificationClient = "svc-notification";

    public SqlServerTestDatabase Database { get; } = new();

    public TestTokenIssuer Tokens { get; } = new();

    public StubServices Stubs { get; } = new();

    public CapturedLogs Logs { get; } = new();

    /// <summary>The fixture's host, created once even when the first requests are concurrent.</summary>
    public WebApplicationFactory<Program> Factory => _factory.Value;

    public virtual void RequireAvailable() => Database.RequireAvailable();

    public virtual async ValueTask InitializeAsync() => await Database.InitializeAsync();

    /// <summary>A host with the fixture settings; <paramref name="configure"/> may override any of them.</summary>
    public WebApplicationFactory<Program> CreateFactory(Action<IWebHostBuilder>? configure = null, bool allowFulfillmentClient = true, bool allowNotificationClient = true) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Order:Authentication:Issuer", TestTokenIssuer.Issuer);
            builder.UseSetting("ConnectionStrings:OrderDatabase", Database.ConnectionString.Length > 0 ? Database.ConnectionString : UnreachableDatabase);
            builder.UseSetting("Order:Database:ApplyMigrationsAtStartup", "false");
            builder.UseSetting("Order:ServiceClient:TokenEndpoint", new Uri(StubServices.Identity, "connect/token").AbsoluteUri);
            builder.UseSetting("Order:ServiceClient:PrivateKeyPath", _keyPath);
            builder.UseSetting("Order:Cart:BaseAddress", StubServices.CartAddress.AbsoluteUri);
            builder.UseSetting("Order:Cart:Timeout", "00:00:01");
            builder.UseSetting("Order:Catalog:BaseAddress", StubServices.CatalogAddress.AbsoluteUri);
            builder.UseSetting("Order:Catalog:Timeout", "00:00:01");
            builder.UseSetting("Order:Inventory:BaseAddress", StubServices.InventoryAddress.AbsoluteUri);
            builder.UseSetting("Order:Inventory:Timeout", "00:00:01");
            builder.UseSetting("Order:Payment:BaseAddress", StubServices.PaymentAddress.AbsoluteUri);
            builder.UseSetting("Order:Payment:Timeout", "00:00:01");
            builder.UseSetting("Order:Saga:Enabled", "false");
            if (allowFulfillmentClient)
            {
                builder.UseSetting("Order:FulfillmentSnapshots:AllowedClientIds:0", FulfillmentClient);
            }

            if (allowNotificationClient)
            {
                builder.UseSetting("Order:NotificationContexts:AllowedClientIds:0", NotificationClient);
            }

            builder.UseSetting("Order:Checkout:InitialBackoff", "00:00:00.010");
            builder.UseSetting("Order:Checkout:MaxBackoff", "00:00:00.050");
            configure?.Invoke(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILogEventSink>(Logs);
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new NonDisposingHandler(Stubs)));
                services.Configure<JwtBearerOptions>(
                    JwtBearerDefaults.AuthenticationScheme,
                    options => options.BackchannelHttpHandler = Tokens.CreateBackChannel());
            });
        });

    /// <summary>
    /// One worker cycle of <paramref name="factory"/> (default: the fixture's host): claims every due saga and runs its
    /// steps, as the hosted worker does. Returns how many sagas it claimed.
    /// </summary>
    public async Task<int> RunSagasAsync(WebApplicationFactory<Program>? factory = null, string owner = "test-worker")
    {
        var services = (factory ?? Factory).Services;
        var claimed = await services.GetRequiredService<SagaClaimStore>().ClaimAsync(owner, 200, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        foreach (var orderId in claimed)
        {
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICheckoutStepRunner>().RunAsync(orderId, owner, TestContext.Current.CancellationToken);
        }

        return claimed.Count;
    }

    /// <summary>
    /// One worker step of one order's saga: claims it with the claim's own predicate (due, lease free or expired), then
    /// runs it, as the worker does. Unlike <see cref="RunSagasAsync"/>, it touches no other test's saga. Returns whether
    /// the saga was claimable.
    /// </summary>
    public async Task<bool> RunSagaAsync(Guid orderId, WebApplicationFactory<Program>? factory = null, string owner = "test-worker")
    {
        var claimed = await Database.ScalarAsync<int>(
            $"UPDATE CheckoutSagas SET LeaseOwner = '{owner}', LeaseExpiresAt = DATEADD(SECOND, 30, SYSUTCDATETIME()) "
            + $"WHERE OrderId = '{orderId}' AND DueAt IS NOT NULL AND DueAt <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0) "
            + "AND (LeaseExpiresAt IS NULL OR LeaseExpiresAt < TODATETIMEOFFSET(SYSUTCDATETIME(), 0)); SELECT @@ROWCOUNT;");
        if (claimed == 0)
        {
            return false;
        }

        await using var scope = (factory ?? Factory).Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ICheckoutStepRunner>().RunAsync(orderId, owner, TestContext.Current.CancellationToken);
        return true;
    }

    /// <summary>Makes an order's saga due now, as if its backoff or deadline had passed.</summary>
    public Task MakeDueAsync(Guid orderId) =>
        Database.ExecuteAsync($"UPDATE CheckoutSagas SET NextAttemptAt = CASE WHEN NextAttemptAt IS NULL THEN NULL ELSE DATEADD(SECOND, -1, SYSUTCDATETIME()) END, DueAt = DATEADD(SECOND, -1, SYSUTCDATETIME()), LeaseOwner = NULL, LeaseExpiresAt = NULL WHERE OrderId = '{orderId}'");

    public HttpClient CreateClient(string? accessToken = null) => CreateClient(Factory, accessToken);

    public static HttpClient CreateClient(WebApplicationFactory<Program> factory, string? accessToken)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var client = factory.CreateClient();
        if (accessToken is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        return client;
    }

    /// <summary>A service token for the internal fulfillment snapshot; every claim can be overridden to test a refusal.</summary>
    public string FulfillmentToken(string client = FulfillmentClient, string scope = "svc.order.fulfillment-snapshots", string audience = "order-api") =>
        Tokens.CreateToken(new TokenSpec { Subject = client, ClientId = client, PrincipalType = "service", Audiences = [audience], Scope = scope });

    /// <summary>A service token for Order's notification context (ADR-043 section 1).</summary>
    public string NotificationToken(string client = NotificationClient, string scope = "svc.order.notification-context", string audience = "order-api") =>
        Tokens.CreateToken(new TokenSpec { Subject = client, ClientId = client, PrincipalType = "service", Audiences = [audience], Scope = scope });

    /// <summary>A storefront customer's token for <paramref name="subject"/>.</summary>
    public string CustomerToken(string subject) => Tokens.CreateToken(TokenSpec.Customer(subject));

    public static string NewCustomer() => $"customer-{Guid.NewGuid():N}";

    /// <summary>Sends a request as <paramref name="subject"/> (a customer) with an optional body and headers.</summary>
    public Task<HttpResponseMessage> SendAsync(string? subject, HttpMethod method, string path, object? body = null, IReadOnlyDictionary<string, string>? headers = null, WebApplicationFactory<Program>? factory = null) =>
        SendWithTokenAsync(subject is null ? null : CustomerToken(subject), method, path, body, headers, factory);

    public async Task<HttpResponseMessage> SendWithTokenAsync(string? token, HttpMethod method, string path, object? body = null, IReadOnlyDictionary<string, string>? headers = null, WebApplicationFactory<Program>? factory = null)
    {
        using var client = CreateClient(factory ?? Factory, token);
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : body as HttpContent ?? JsonContent.Create(body) };
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary><c>POST /api/v1/orders</c> as <paramref name="subject"/>.</summary>
    public Task<HttpResponseMessage> CheckoutAsync(string subject, int cartVersion, string? key = null, WebApplicationFactory<Program>? factory = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        var all = new Dictionary<string, string>(headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase) { ["Idempotency-Key"] = key ?? Guid.NewGuid().ToString("D") };
        return SendAsync(subject, HttpMethod.Post, "/api/v1/orders", new { cartVersion }, all, factory);
    }

    public async Task<JsonElement> GetOrderAsync(string subject, Guid orderId)
    {
        using var response = await SendAsync(subject, HttpMethod.Get, $"/api/v1/orders/{orderId}");
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return await ReadAsync(response);
    }

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        return document.RootElement.Clone();
    }

    /// <summary>Asserts an Order problem response and returns its body.</summary>
    public static async Task<JsonElement> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        ArgumentNullException.ThrowIfNull(response);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == status, $"Expected {status}, got {response.StatusCode}: {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(body).RootElement.Clone();
        Assert.Equal($"https://errors.enterprisecommerce.example/order/{code}", problem.GetProperty("type").GetString());
        Assert.True(problem.TryGetProperty("correlationId", out _), "A problem carries the correlation ID.");
        return problem;
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (_factory.IsValueCreated)
        {
            await _factory.Value.DisposeAsync();
        }

        await Database.DisposeAsync();
        Tokens.Dispose();
        Stubs.Dispose();
        File.Delete(_keyPath);
        GC.SuppressFinalize(this);
    }

    /// <summary>Lets the HTTP client factory rotate handlers without disposing the shared stub.</summary>
    private sealed class NonDisposingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing)
        {
        }
    }
}

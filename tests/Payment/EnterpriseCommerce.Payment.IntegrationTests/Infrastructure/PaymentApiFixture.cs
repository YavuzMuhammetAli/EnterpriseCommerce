using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EnterpriseCommerce.Payment.Application.Payments;
using EnterpriseCommerce.Payment.Infrastructure.Processing;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;

namespace EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;

/// <summary>
/// The real Payment host on its own throwaway SQL Server database, with <see cref="TestTokenIssuer"/> as the token issuer
/// and the real simulated provider on the same database's ledger. The worker is off: tests run its cycles explicitly with
/// <see cref="RunPaymentAsync"/>, so every reconciliation step is deterministic. Kafka is not configured, so the relay and
/// the consumer are disabled and events stay pending.
/// </summary>
public class PaymentApiFixture : IAsyncLifetime
{
    public const string OrderClient = "svc-order";
    public const string ServiceAudience = "payment-api";
    public const string Scope = "svc.payment.payments";

    /// <summary>The simulator's delay of the delayed scenarios in these tests.</summary>
    public static readonly TimeSpan DelayedResultAfter = TimeSpan.FromSeconds(2);

    private readonly Lazy<WebApplicationFactory<Program>> _factory;

    public PaymentApiFixture() => _factory = new(() => CreateFactory(), LazyThreadSafetyMode.ExecutionAndPublication);

    public SqlServerTestDatabase Database { get; } = new();

    public TestTokenIssuer Tokens { get; } = new();

    public CapturedLogs Logs { get; } = new();

    public WebApplicationFactory<Program> Factory => _factory.Value;

    public virtual void RequireAvailable() => Database.RequireAvailable();

    public virtual async ValueTask InitializeAsync() => await Database.InitializeAsync();

    /// <summary>A host with the fixture settings; <paramref name="configure"/> may override any of them.</summary>
    public WebApplicationFactory<Program> CreateFactory(Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Payment:Authentication:Issuer", TestTokenIssuer.Issuer);
            builder.UseSetting("ConnectionStrings:PaymentDatabase", Database.ConnectionString.Length > 0 ? Database.ConnectionString : "Server=tcp:127.0.0.1,1;Connect Timeout=1;TrustServerCertificate=true");
            builder.UseSetting("Payment:Database:ApplyMigrationsAtStartup", "false");
            builder.UseSetting("Payment:Payments:AllowedClientIds:0", OrderClient);
            builder.UseSetting("Payment:Provider:Kind", "Simulated");
            builder.UseSetting("Payment:Provider:Simulated:DelayedResultAfter", DelayedResultAfter.ToString("c", CultureInfo.InvariantCulture));
            builder.UseSetting("Payment:Worker:Enabled", "false");
            // A backoff long enough that one run stops after a step without a definitive answer; the tests step through
            // the backoff explicitly (MakeDueAsync), so nothing waits for it.
            builder.UseSetting("Payment:Processing:InitialBackoff", "00:00:02");
            builder.UseSetting("Payment:Processing:MaxBackoff", "00:00:05");
            builder.UseSetting("Payment:Processing:SubmissionSettleTime", "00:00:01");
            configure?.Invoke(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILogEventSink>(Logs);
                services.Configure<JwtBearerOptions>(
                    JwtBearerDefaults.AuthenticationScheme,
                    options => options.BackchannelHttpHandler = Tokens.CreateBackChannel());
            });
        });

    /// <summary>The service token of an allowed client, or of <paramref name="client"/> with <paramref name="scope"/>.</summary>
    public string ServiceToken(string client = OrderClient, string scope = Scope, string audience = ServiceAudience) =>
        Tokens.CreateToken(new TokenSpec { Subject = client, ClientId = client, PrincipalType = "service", Audiences = [audience], Scope = scope });

    public string CustomerToken(string subject) => Tokens.CreateToken(TokenSpec.Customer(subject));

    public static string NewCustomer() => $"customer-{Guid.NewGuid():N}";

    /// <summary>A valid create body for a new order of <paramref name="customer"/>.</summary>
    public static Dictionary<string, object?> NewRequest(string customer, string method = "sim-approve", TimeSpan? window = null, decimal amount = 59.97m, Guid? orderId = null, Guid? tenantId = null) => new()
    {
        ["orderId"] = orderId ?? Guid.CreateVersion7(),
        ["tenantId"] = tenantId ?? Guid.Parse("019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b"),
        ["orderNumber"] = "EC-0000000042",
        ["customerSubject"] = customer,
        ["amount"] = new { amount, currency = "EUR" },
        ["payBy"] = DateTimeOffset.UtcNow + (window ?? TimeSpan.FromMinutes(13)),
        ["paymentMethod"] = method,
    };

    /// <summary><c>POST /internal/v1/payments</c> as the allowed Order client (or <paramref name="token"/>).</summary>
    public Task<HttpResponseMessage> CreateAsync(object body, string? key = null, string? token = null, WebApplicationFactory<Program>? factory = null, string? correlationId = null)
    {
        var headers = new Dictionary<string, string> { ["Idempotency-Key"] = key ?? $"order-{Guid.NewGuid():D}" };
        if (correlationId is not null)
        {
            headers["X-Correlation-ID"] = correlationId;
        }

        return SendWithTokenAsync(token ?? ServiceToken(), HttpMethod.Post, "/internal/v1/payments", body, headers, factory);
    }

    /// <summary>Creates a payment and returns its ID (any accepted status).</summary>
    public async Task<Guid> CreatePaymentAsync(Dictionary<string, object?> body, string? key = null)
    {
        using var response = await CreateAsync(body, key);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return (await ReadAsync(response)).GetProperty("id").GetGuid();
    }

    public async Task<HttpResponseMessage> SendWithTokenAsync(string? token, HttpMethod method, string path, object? body = null, IReadOnlyDictionary<string, string>? headers = null, WebApplicationFactory<Program>? factory = null)
    {
        using var client = (factory ?? Factory).CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : body as HttpContent ?? JsonContent.Create(body) };
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// One worker step of one payment: claims it with the claim's own predicate (due, lease free or expired), then runs
    /// it, as the worker does. It touches no other test's payment. Returns whether the payment was claimable.
    /// </summary>
    public async Task<bool> RunPaymentAsync(Guid paymentId, WebApplicationFactory<Program>? factory = null, string owner = "test-worker")
    {
        var claimed = await Database.ScalarAsync<int>(
            "UPDATE Payments SET LeaseOwner = @owner, LeaseExpiresAt = DATEADD(SECOND, 30, SYSUTCDATETIME()) "
            + "WHERE Id = @id AND NextAttemptAt IS NOT NULL AND NextAttemptAt <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0) "
            + "AND (LeaseExpiresAt IS NULL OR LeaseExpiresAt < TODATETIMEOFFSET(SYSUTCDATETIME(), 0)); SELECT @@ROWCOUNT;",
            ("@owner", owner),
            ("@id", paymentId));
        if (claimed == 0)
        {
            return false;
        }

        await using var scope = (factory ?? Factory).Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPaymentStepRunner>().RunAsync(paymentId, owner, TestContext.Current.CancellationToken);
        return true;
    }

    /// <summary>Runs the payment's due steps until it is no longer due, or the bound of runs is reached.</summary>
    public async Task SettleAsync(Guid paymentId, int maxRuns = 20)
    {
        for (var run = 0; run < maxRuns; run++)
        {
            await MakeDueAsync(paymentId);
            if (!await RunPaymentAsync(paymentId))
            {
                return;
            }
        }
    }

    /// <summary>Makes a payment due now, as if its backoff had passed (a payment with nothing due stays so).</summary>
    public Task MakeDueAsync(Guid paymentId) =>
        Database.ExecuteAsync(
            "UPDATE Payments SET NextAttemptAt = CASE WHEN NextAttemptAt IS NULL THEN NULL ELSE DATEADD(SECOND, -1, SYSUTCDATETIME()) END, LeaseOwner = NULL, LeaseExpiresAt = NULL WHERE Id = @id",
            ("@id", paymentId));

    /// <summary>The claim store's claim, as one worker cycle makes it.</summary>
    public Task<IReadOnlyList<Guid>> ClaimAsync(string owner, int batch = 200) =>
        Factory.Services.GetRequiredService<PaymentClaimStore>().ClaimAsync(owner, batch, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

    public async Task<Dictionary<string, object?>> PaymentRowAsync(Guid paymentId) =>
        Assert.Single(await Database.RowsAsync("SELECT * FROM Payments WHERE Id = @id", ("@id", paymentId)));

    public Task<List<Dictionary<string, object?>>> OperationsAsync(Guid paymentId) =>
        Database.RowsAsync("SELECT * FROM ProviderOperations WHERE PaymentId = @id ORDER BY Kind, Sequence", ("@id", paymentId));

    public Task<List<Dictionary<string, object?>>> TransitionsAsync(Guid paymentId) =>
        Database.RowsAsync("SELECT * FROM PaymentTransitions WHERE PaymentId = @id ORDER BY Version", ("@id", paymentId));

    /// <summary>The simulated provider's ledger rows of one payment (its charge and refunds).</summary>
    public Task<List<Dictionary<string, object?>>> LedgerAsync(Guid paymentId) =>
        Database.RowsAsync(
            "SELECT * FROM simulator.Operations WHERE IdempotencyKey = @charge OR ChargeKey = @charge ORDER BY Kind, IdempotencyKey",
            ("@charge", $"charge-{paymentId:D}"));

    public Task<List<Dictionary<string, object?>>> OutboxAsync(Guid paymentId) =>
        Database.RowsAsync("SELECT * FROM OutboxMessages WHERE JSON_VALUE(Envelope, '$.aggregateId') = @id ORDER BY Sequence", ("@id", paymentId.ToString("D")));

    public async Task<string> StatusAsync(Guid paymentId) => (string)(await PaymentRowAsync(paymentId))["Status"]!;

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        return document.RootElement.Clone();
    }

    /// <summary>Asserts a Payment problem response and returns its body.</summary>
    public static async Task<JsonElement> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        ArgumentNullException.ThrowIfNull(response);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == status, $"Expected {status}, got {response.StatusCode}: {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(body).RootElement.Clone();
        Assert.Equal($"https://errors.enterprisecommerce.example/payment/{code}", problem.GetProperty("type").GetString());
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
        GC.SuppressFinalize(this);
    }
}

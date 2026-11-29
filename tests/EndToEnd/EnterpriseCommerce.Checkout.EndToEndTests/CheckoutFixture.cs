extern alias OrderApi;
extern alias PaymentApi;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using OrderProgram = OrderApi::Program;
using PaymentProgram = PaymentApi::Program;

namespace EnterpriseCommerce.Checkout.EndToEndTests;

/// <summary>
/// Order and Payment, both real, both with their workers, relays and consumers running, on their own throwaway SQL
/// Server databases and their own Kafka topics of the real broker (<c>EC_TEST_SQLSERVER</c>, <c>EC_TEST_KAFKA</c>).
/// Order calls Payment's internal API in process with a real <c>svc-order</c> service token; Cart, Catalog and Inventory
/// are Order's contract-pinned stubs. One token issuer serves both hosts.
/// </summary>
public sealed class CheckoutFixture : IAsyncLifetime
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private readonly string? _server = Environment.GetEnvironmentVariable("EC_TEST_SQLSERVER");
    private readonly string? _kafka = Environment.GetEnvironmentVariable("EC_TEST_KAFKA") is { Length: > 0 } value ? value : null;
    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private readonly string _keyPath = Path.Combine(Path.GetTempPath(), $"ec-e2e-{Guid.NewGuid():N}.pem");
    private WebApplicationFactory<OrderProgram>? _order;
    private WebApplicationFactory<PaymentProgram>? _payment;

    public TestTokenIssuer Tokens { get; } = new();

    public StubServices Stubs { get; } = new();

    public string OrderDatabase { get; private set; } = string.Empty;

    public string PaymentDatabase { get; private set; } = string.Empty;

    public string OrderEventsTopic => $"test.e2e.order-events.{_suffix}";

    public string PaymentEventsTopic => $"test.e2e.payment-events.{_suffix}";

    public WebApplicationFactory<OrderProgram> Order => _order ?? throw new InvalidOperationException("The fixture is not available.");

    public WebApplicationFactory<PaymentProgram> Payment => _payment ?? throw new InvalidOperationException("The fixture is not available.");

    public bool IsAvailable => _server is { Length: > 0 } && _kafka is not null;

    public void RequireAvailable()
    {
        if (IsAvailable)
        {
            return;
        }

        const string message = "End-to-end checkout test: set EC_TEST_SQLSERVER and EC_TEST_KAFKA (docker compose --profile sqlserver --profile kafka).";
        if (string.Equals(Environment.GetEnvironmentVariable("EC_REQUIRE_INFRA_TESTS"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Fail($"EC_REQUIRE_INFRA_TESTS is set but the infrastructure is not configured. {message}");
        }

        Assert.Skip(message);
    }

    public async ValueTask InitializeAsync()
    {
        if (!IsAvailable)
        {
            return;
        }

        using (var rsa = System.Security.Cryptography.RSA.Create(2048))
        {
            await File.WriteAllTextAsync(_keyPath, rsa.ExportPkcs8PrivateKeyPem());
        }

        OrderDatabase = new SqlConnectionStringBuilder(_server) { InitialCatalog = $"ec_e2e_order_{_suffix}" }.ConnectionString;
        PaymentDatabase = new SqlConnectionStringBuilder(_server) { InitialCatalog = $"ec_e2e_payment_{_suffix}" }.ConnectionString;
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = _kafka }).Build())
        {
            string[] topics = [OrderEventsTopic, PaymentEventsTopic, $"{OrderEventsTopic}.payment-dlt", $"{PaymentEventsTopic}.order-dlt"];
            await admin.CreateTopicsAsync(topics.Select(name => new TopicSpecification { Name = name, NumPartitions = 3, ReplicationFactor = 1 }));
        }

        _payment = StartPayment();
        _ = _payment.Services;
        _order = new WebApplicationFactory<OrderProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Order:Authentication:Issuer", TestTokenIssuer.Issuer);
            builder.UseSetting("ConnectionStrings:OrderDatabase", OrderDatabase);
            builder.UseSetting("Order:Database:ApplyMigrationsAtStartup", "true");
            builder.UseSetting("Order:ServiceClient:TokenEndpoint", new Uri(StubServices.Identity, "connect/token").AbsoluteUri);
            builder.UseSetting("Order:ServiceClient:PrivateKeyPath", _keyPath);
            builder.UseSetting("Order:Cart:BaseAddress", StubServices.CartAddress.AbsoluteUri);
            builder.UseSetting("Order:Catalog:BaseAddress", StubServices.CatalogAddress.AbsoluteUri);
            builder.UseSetting("Order:Inventory:BaseAddress", StubServices.InventoryAddress.AbsoluteUri);
            builder.UseSetting("Order:Payment:BaseAddress", StubServices.PaymentAddress.AbsoluteUri);
            builder.UseSetting("Order:Payment:Timeout", "00:00:05");
            builder.UseSetting("Order:Saga:PollInterval", "00:00:00.200");
            builder.UseSetting("Order:Checkout:InitialBackoff", "00:00:00.050");
            builder.UseSetting("Order:Checkout:MaxBackoff", "00:00:00.200");
            builder.UseSetting("Order:Kafka:BootstrapServers", _kafka);
            builder.UseSetting("Order:Kafka:MessageTimeout", "00:00:10");
            builder.UseSetting("Order:Outbox:Topic", OrderEventsTopic);
            builder.UseSetting("Order:Outbox:PollInterval", "00:00:00.100");
            builder.UseSetting("Order:Consumer:Enabled", "false");
            builder.UseSetting("Order:PaymentConsumer:Topic", PaymentEventsTopic);
            builder.UseSetting("Order:PaymentConsumer:GroupId", $"test.e2e.order-payments.{_suffix}");
            builder.UseSetting("Order:PaymentConsumer:DeadLetterTopic", $"{OrderEventsTopic}.payment-dlt");
            builder.UseSetting("Order:PaymentConsumer:RetryInitialBackoff", "00:00:00.050");
            builder.UseSetting("Order:PaymentConsumer:RetryMaxBackoff", "00:00:00.200");
            builder.ConfigureTestServices(services =>
            {
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new Router(this)));
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options => options.BackchannelHttpHandler = Tokens.CreateBackChannel());
            });
        });
        _ = _order.Services;
    }

    /// <summary>A Payment host on the fixture's database and topics: the first one, or a restarted one.</summary>
    public WebApplicationFactory<PaymentProgram> StartPayment(Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<PaymentProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Payment:Authentication:Issuer", TestTokenIssuer.Issuer);
            builder.UseSetting("ConnectionStrings:PaymentDatabase", PaymentDatabase);
            builder.UseSetting("Payment:Database:ApplyMigrationsAtStartup", "true");
            builder.UseSetting("Payment:Payments:AllowedClientIds:0", "svc-order");
            builder.UseSetting("Payment:Provider:Kind", "Simulated");
            builder.UseSetting("Payment:Provider:Simulated:DelayedResultAfter", "00:00:03");
            builder.UseSetting("Payment:Worker:PollInterval", "00:00:00.200");
            builder.UseSetting("Payment:Processing:InitialBackoff", "00:00:00.100");
            builder.UseSetting("Payment:Processing:MaxBackoff", "00:00:00.500");
            builder.UseSetting("Payment:Processing:SubmissionSettleTime", "00:00:01");
            builder.UseSetting("Payment:Kafka:BootstrapServers", _kafka);
            builder.UseSetting("Payment:Kafka:MessageTimeout", "00:00:10");
            builder.UseSetting("Payment:Outbox:Topic", PaymentEventsTopic);
            builder.UseSetting("Payment:Outbox:PollInterval", "00:00:00.100");
            builder.UseSetting("Payment:Consumer:Topic", OrderEventsTopic);
            builder.UseSetting("Payment:Consumer:GroupId", $"test.e2e.payment-orders.{_suffix}");
            builder.UseSetting("Payment:Consumer:DeadLetterTopic", $"{PaymentEventsTopic}.order-dlt");
            builder.UseSetting("Payment:Consumer:RetryInitialBackoff", "00:00:00.050");
            builder.UseSetting("Payment:Consumer:RetryMaxBackoff", "00:00:00.200");
            configure?.Invoke(builder);
            builder.ConfigureTestServices(services =>
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options => options.BackchannelHttpHandler = Tokens.CreateBackChannel()));
        });

    /// <summary>Stops the current Payment host (a crash or a deployment) and starts another on the same state.</summary>
    public async Task RestartPaymentAsync(Action<IWebHostBuilder>? configure = null)
    {
        await Payment.DisposeAsync();
        _payment = StartPayment(configure);
        _ = _payment.Services;
    }

    /// <summary>A merchant with one published, stocked product, and a new customer's cart of 2 of it at 19.99 EUR.</summary>
    public (Guid Merchant, string Customer, int CartVersion, Guid VariantId) OpenShop()
    {
        var merchant = Guid.CreateVersion7();
        var variant = Guid.CreateVersion7();
        var product = Stubs.Catalog.Publish(merchant, (variant, 19.99m));
        Stubs.Inventory.Stock(merchant, variant, 100);
        var customer = $"customer-{Guid.NewGuid():N}";
        var (_, version) = Stubs.Cart.Put(customer, merchant, "EUR", [new StubCartLine(product, variant, 2, 19.99m)]);
        return (merchant, customer, version, variant);
    }

    public async Task<HttpResponseMessage> SendAsync(string customer, HttpMethod method, string path, object? body = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var client = Order.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Tokens.CreateToken(TokenSpec.Customer(customer)));
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Checks out the customer's cart; returns the order once it awaits payment.</summary>
    public async Task<Guid> CheckoutAsync(string customer, int cartVersion)
    {
        using var response = await SendAsync(customer, HttpMethod.Post, "/api/v1/orders", new { cartVersion }, new Dictionary<string, string> { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") });
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.Created, body);
        var order = JsonDocument.Parse(body).RootElement;
        Assert.Equal("AwaitingPayment", order.GetProperty("status").GetString());
        return order.GetProperty("id").GetGuid();
    }

    public async Task<HttpResponseMessage> PayAsync(string customer, Guid orderId, string method) =>
        await SendAsync(customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/payment", new { paymentMethod = method });

    public async Task<JsonElement> OrderAsync(string customer, Guid orderId)
    {
        using var response = await SendAsync(customer, HttpMethod.Get, $"/api/v1/orders/{orderId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.Clone();
    }

    /// <summary>The customer's payment, read at Payment's public API with the same storefront token.</summary>
    public async Task<JsonElement> PaymentAsync(string customer, Guid paymentId)
    {
        using var client = Payment.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Tokens.CreateToken(TokenSpec.Customer(customer)));
        using var response = await client.GetAsync($"/api/v1/payments/{paymentId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.Clone();
    }

    public Task WaitForOrderAsync(string customer, Guid orderId, string status) =>
        EventuallyAsync(async () => (await OrderAsync(customer, orderId)).GetProperty("status").GetString() == status, $"order {orderId} becomes {status}");

    public Task WaitForPaymentAsync(Guid orderId, string status) =>
        EventuallyAsync(async () => await PaymentStatusAsync(orderId) == status, $"the payment of order {orderId} becomes {status}");

    public async Task<string?> PaymentStatusAsync(Guid orderId) =>
        await ScalarAsync<string?>(PaymentDatabase, "SELECT Status FROM Payments WHERE OrderId = @order", ("@order", orderId));

    public static async Task<T> ScalarAsync<T>(string database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(database);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        return result is null or DBNull ? default! : (T)result;
    }

    public static async Task ExecuteAsync(string database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(database);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Republishes every message of <paramref name="topic"/> of one aggregate: a broker redelivery or a replay.</summary>
    public async Task<int> RepublishAsync(string topic, Guid aggregateId)
    {
        var messages = Read(topic, aggregateId);
        using var producer = new ProducerBuilder<byte[]?, byte[]>(new ProducerConfig { BootstrapServers = _kafka, Acks = Acks.All }).Build();
        foreach (var message in messages)
        {
            await producer.ProduceAsync(topic, new Message<byte[]?, byte[]> { Key = message.Message.Key, Value = message.Message.Value, Headers = message.Message.Headers }, TestContext.Current.CancellationToken);
        }

        return messages.Count;
    }

    /// <summary>Publishes an extra envelope to a topic with the producer's headers (an out-of-order or foreign fact).</summary>
    public async Task PublishAsync(string topic, string key, string envelope)
    {
        using var document = JsonDocument.Parse(envelope);
        var root = document.RootElement;
        var headers = new Headers
        {
            { "event-id", Encoding.UTF8.GetBytes(root.GetProperty("eventId").GetString()!) },
            { "event-type", Encoding.UTF8.GetBytes(root.GetProperty("eventType").GetString()!) },
            { "event-version", Encoding.UTF8.GetBytes(root.GetProperty("eventVersion").GetInt32().ToString(CultureInfo.InvariantCulture)) },
            { "correlation-id", Encoding.UTF8.GetBytes(root.GetProperty("correlationId").GetString()!) },
            { "content-type", Encoding.UTF8.GetBytes("application/json") },
        };
        using var producer = new ProducerBuilder<byte[]?, byte[]>(new ProducerConfig { BootstrapServers = _kafka, Acks = Acks.All }).Build();
        await producer.ProduceAsync(topic, new Message<byte[]?, byte[]> { Key = Encoding.UTF8.GetBytes(key), Value = Encoding.UTF8.GetBytes(envelope), Headers = headers }, TestContext.Current.CancellationToken);
    }

    /// <summary>Every message of one aggregate on a topic, from the beginning.</summary>
    public List<ConsumeResult<byte[]?, byte[]>> Read(string topic, Guid aggregateId)
    {
        using var consumer = new ConsumerBuilder<byte[]?, byte[]>(new ConsumerConfig { BootstrapServers = _kafka, GroupId = $"test-reader-{Guid.NewGuid():N}", EnableAutoCommit = false }).Build();
        var watermarks = Enumerable.Range(0, 3).Select(partition => consumer.QueryWatermarkOffsets(new TopicPartition(topic, partition), TimeSpan.FromSeconds(10))).ToList();
        consumer.Assign(Enumerable.Range(0, 3).Select(partition => new TopicPartitionOffset(topic, partition, Offset.Beginning)));
        var total = watermarks.Sum(watermark => watermark.High.Value);
        var messages = new List<ConsumeResult<byte[]?, byte[]>>();
        var read = 0L;
        var expires = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (read < total && DateTimeOffset.UtcNow < expires)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(250)) is { Message: not null } result)
            {
                read++;
                if (JsonDocument.Parse(result.Message.Value).RootElement.GetProperty("aggregateId").GetGuid() == aggregateId)
                {
                    messages.Add(result);
                }
            }
        }

        consumer.Close();
        return messages;
    }

    public static async Task EventuallyAsync(Func<Task<bool>> condition, string description)
    {
        var expires = DateTimeOffset.UtcNow + Deadline;
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow >= expires)
            {
                Assert.Fail($"Not reached within {Deadline}: {description}.");
            }

            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_order is not null)
        {
            await _order.DisposeAsync();
        }

        if (_payment is not null)
        {
            await _payment.DisposeAsync();
        }

        if (IsAvailable)
        {
            SqlConnection.ClearAllPools();
            foreach (var database in new[] { OrderDatabase, PaymentDatabase })
            {
                var name = new SqlConnectionStringBuilder(database).InitialCatalog;
                await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_server) { InitialCatalog = "master" }.ConnectionString);
                await connection.OpenAsync();
                await using var command = new SqlCommand(
                    "IF DB_ID(@name) IS NOT NULL BEGIN DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@name) + N';'; EXEC (@sql); END",
                    connection);
                command.Parameters.AddWithValue("@name", name);
                await command.ExecuteNonQueryAsync();
            }

            using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = _kafka }).Build();
            try
            {
                await admin.DeleteTopicsAsync([OrderEventsTopic, PaymentEventsTopic, $"{OrderEventsTopic}.payment-dlt", $"{PaymentEventsTopic}.order-dlt"]);
            }
            catch (DeleteTopicsException)
            {
                // Best effort.
            }
        }

        Tokens.Dispose();
        Stubs.Dispose();
        File.Delete(_keyPath);
    }

    /// <summary>
    /// Order's outbound HTTP: Payment's host in process, a real service token from the shared issuer, and the stubs for
    /// everything else.
    /// </summary>
    private sealed class Router(CheckoutFixture fixture) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _stubs = new(fixture.Stubs, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == StubServices.Identity.Host && uri.AbsolutePath.EndsWith("/connect/token", StringComparison.Ordinal))
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                var scope = Uri.UnescapeDataString(form.Split('&').Select(pair => pair.Split('=')).Single(pair => pair[0] == "scope")[1].Replace('+', ' '));
                var audience = scope == "svc.payment.payments" ? "payment-api" : "other-api";
                var token = fixture.Tokens.CreateToken(new TokenSpec { Subject = "svc-order", ClientId = "svc-order", PrincipalType = "service", Audiences = [audience], Scope = scope });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { access_token = token, token_type = "Bearer", expires_in = 300 }), Encoding.UTF8, "application/json"),
                };
            }

            if (uri.Host == StubServices.PaymentAddress.Host)
            {
                // Into Payment's in-process server, at the same path.
                using var payment = new HttpMessageInvoker(fixture.Payment.Server.CreateHandler());
                request.RequestUri = new Uri(fixture.Payment.Server.BaseAddress, uri.PathAndQuery);
                return await payment.SendAsync(request, cancellationToken);
            }

            return await _stubs.SendAsync(request, cancellationToken);
        }
    }
}

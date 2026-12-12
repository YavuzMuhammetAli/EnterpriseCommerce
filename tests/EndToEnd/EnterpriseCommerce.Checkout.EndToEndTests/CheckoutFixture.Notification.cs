extern alias NotificationApi;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using NotificationProgram = NotificationApi::Program;

namespace EnterpriseCommerce.Checkout.EndToEndTests;

/// <summary>
/// A <see cref="CheckoutFixture"/> that also hosts the real Notification service (ADR-040 to ADR-044): its three inbox
/// consumers read the real <c>order.events</c>, <c>payment.events</c> and <c>fulfillment.events</c> topics that the real
/// Order, Payment and Fulfillment hosts write, its delivery worker sends through the real SMTP adapter to a
/// <b>scripted fake SMTP server</b>, and its call to Order's notification context reaches the real Order host in process
/// with a real <c>svc-notification</c> token. <b>Stubs:</b> Identity's notification address and Tenant &amp; Merchant's
/// notification recipients (see <see cref="NotificationStubs"/>).
/// </summary>
public sealed class CheckoutNotificationFixture() : CheckoutFixture(withNotification: true);

public partial class CheckoutFixture
{
    private readonly bool _withNotification;
    private WebApplicationFactory<NotificationProgram>? _notification;
    private FakeSmtpServer? _smtp;

    /// <summary>The stubs of the two services that are not hosted here: Identity's notification address and Tenant &amp; Merchant's recipients.</summary>
    public NotificationStubs NotificationStubs { get; } = new();

    public string NotificationDatabase { get; private set; } = string.Empty;

    public string NotificationOrderGroup => $"test.e2e.notification-orders.{_suffix}";

    public string NotificationPaymentGroup => $"test.e2e.notification-payments.{_suffix}";

    public string NotificationFulfillmentGroup => $"test.e2e.notification-fulfillments.{_suffix}";

    public WebApplicationFactory<NotificationProgram> Notification => _notification ?? throw new InvalidOperationException("The Notification host is not available.");

    /// <summary>The scripted fake SMTP server that Notification sends to. It is a fake, not a provider.</summary>
    internal FakeSmtpServer Smtp => _smtp ?? throw new InvalidOperationException("The fake SMTP server is not available.");

    private string[] AllTopics =>
    [
        OrderEventsTopic,
        PaymentEventsTopic,
        FulfillmentEventsTopic,
        $"{OrderEventsTopic}.payment-dlt",
        $"{PaymentEventsTopic}.order-dlt",
        $"{OrderEventsTopic}.fulfillment-dlt",
        .. _withNotification ? (string[])[$"{OrderEventsTopic}.notification-dlt", $"{PaymentEventsTopic}.notification-dlt", $"{FulfillmentEventsTopic}.notification-dlt"] : [],
    ];

    private Task StartNotificationSupportAsync()
    {
        if (!_withNotification)
        {
            return Task.CompletedTask;
        }

        NotificationDatabase = new SqlConnectionStringBuilder(_server) { InitialCatalog = $"ec_e2e_notification_{_suffix}" }.ConnectionString;
        _smtp = FakeSmtpServer.Start();
        _notification = StartNotification();
        _ = _notification.Services;
        return Task.CompletedTask;
    }

    private async Task StopNotificationSupportAsync()
    {
        if (_notification is not null)
        {
            await _notification.DisposeAsync();
        }

        if (_smtp is not null)
        {
            await _smtp.DisposeAsync();
        }
    }

    /// <summary>A Notification host on the fixture's database, topics and groups: the first one, or a restarted one.</summary>
    public WebApplicationFactory<NotificationProgram> StartNotification(Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<NotificationProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Notification:Authentication:Issuer", TestTokenIssuer.Issuer);
            builder.UseSetting("ConnectionStrings:NotificationDatabase", NotificationDatabase);
            builder.UseSetting("Notification:Database:ApplyMigrationsAtStartup", "true");
            builder.UseSetting("Notification:ServiceClient:TokenEndpoint", new Uri(StubServices.Identity, "connect/token").AbsoluteUri);
            builder.UseSetting("Notification:ServiceClient:PrivateKeyPath", _keyPath);
            builder.UseSetting("Notification:OrderContexts:BaseAddress", OrderAddress.AbsoluteUri);
            builder.UseSetting("Notification:MerchantRecipients:BaseAddress", TenantMerchantAddress.AbsoluteUri);
            builder.UseSetting("Notification:RecipientAddresses:BaseAddress", StubServices.Identity.AbsoluteUri);
            builder.UseSetting("Notification:Email:Provider", "DevelopmentSink");
            builder.UseSetting("Notification:Email:Host", "127.0.0.1");
            builder.UseSetting("Notification:Email:Port", Smtp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Notification:Email:Security", "None");
            builder.UseSetting("Notification:Email:FromAddress", "notifications@example.test");
            builder.UseSetting("Notification:Email:Timeout", "00:00:03");
            builder.UseSetting("Notification:Delivery:PollInterval", "00:00:00.100");
            builder.UseSetting("Notification:Kafka:BootstrapServers", _kafka);
            builder.UseSetting("Notification:Kafka:MessageTimeout", "00:00:10");
            Consumer(builder, "OrderConsumer", OrderEventsTopic, NotificationOrderGroup, $"{OrderEventsTopic}.notification-dlt");
            Consumer(builder, "PaymentConsumer", PaymentEventsTopic, NotificationPaymentGroup, $"{PaymentEventsTopic}.notification-dlt");
            Consumer(builder, "FulfillmentConsumer", FulfillmentEventsTopic, NotificationFulfillmentGroup, $"{FulfillmentEventsTopic}.notification-dlt");
            configure?.Invoke(builder);
            builder.ConfigureTestServices(services =>
            {
                foreach (var scheme in new[] { "customer", "merchant", "service" })
                {
                    services.Configure<JwtBearerOptions>(scheme, options => options.BackchannelHttpHandler = Tokens.CreateBackChannel());
                }

                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new NotificationRouter(this)));
            });
        });

    private static void Consumer(IWebHostBuilder builder, string section, string topic, string group, string deadLetterTopic)
    {
        builder.UseSetting($"Notification:{section}:Topic", topic);
        builder.UseSetting($"Notification:{section}:GroupId", group);
        builder.UseSetting($"Notification:{section}:DeadLetterTopic", deadLetterTopic);
        builder.UseSetting($"Notification:{section}:RetryInitialBackoff", "00:00:00.050");
        builder.UseSetting($"Notification:{section}:RetryMaxBackoff", "00:00:00.200");
    }

    /// <summary>Stops the current Notification host (a crash or a deployment) and starts another on the same state.</summary>
    public async Task RestartNotificationAsync(Action<IWebHostBuilder>? configure = null)
    {
        await Notification.DisposeAsync();
        _notification = StartNotification(configure);
        _ = _notification.Services;
    }

    /// <summary>Stops the Notification host and leaves it stopped (nothing consumes, nothing is delivered).</summary>
    public async Task StopNotificationAsync()
    {
        if (_notification is not null)
        {
            await _notification.DisposeAsync();
            _notification = null;
        }
    }

    /// <summary>Moves a stopped group's committed offsets of the topic back to the beginning: the documented gap replay.</summary>
    public async Task ResetToEarliestAsync(string groupId, string topic)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = _kafka }).Build();
        await admin.AlterConsumerGroupOffsetsAsync(
        [
            new ConsumerGroupTopicPartitionOffsets(groupId, [.. Enumerable.Range(0, 3).Select(partition => new TopicPartitionOffset(topic, partition, 0))]),
        ]);
    }

    /// <summary>Starts the Notification host after <see cref="StopNotificationAsync"/>.</summary>
    public void StartNotificationAgain(Action<IWebHostBuilder>? configure = null)
    {
        _notification = StartNotification(configure);
        _ = _notification.Services;
    }

    /// <summary>A request to Notification's public API with a merchant-portal user token (audience <c>ec-merchant</c>).</summary>
    public async Task<HttpResponseMessage> NotificationAsMerchantAsync(string subject, HttpMethod method, string path, string? json = null, string? ifMatch = null)
    {
        using var client = Notification.CreateClient();
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MerchantToken(subject));
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Notification's outbound HTTP: Order's host in process (its real notification-context endpoint and policy, with a real
    /// <c>svc-notification</c> token from the shared issuer), and the two <b>stubs</b> at the HTTP level, Identity's
    /// notification address and Tenant &amp; Merchant's notification recipients (<see cref="NotificationStubs"/>).
    /// </summary>
    private sealed class NotificationRouter(CheckoutFixture fixture) : HttpMessageHandler
    {
        private const string TenantNotFoundType = "https://errors.enterprisecommerce.example/tenant-merchant/tenant-not-found";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var stubs = fixture.NotificationStubs;
            if (uri.Host == StubServices.Identity.Host && uri.AbsolutePath.EndsWith("/connect/token", StringComparison.Ordinal))
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                var scope = Uri.UnescapeDataString(form.Split('&').Select(pair => pair.Split('=')).Single(pair => pair[0] == "scope")[1].Replace('+', ' '));
                var audience = scope switch
                {
                    "svc.order.notification-context" => "order-api",
                    "svc.tenant-merchant.notification-recipients" => "tenant-merchant-api",
                    _ => "identity-api",
                };
                var token = fixture.Tokens.CreateToken(new TokenSpec { Subject = "svc-notification", ClientId = "svc-notification", PrincipalType = "service", Audiences = [audience], Scope = scope });
                return Json(HttpStatusCode.OK, new { access_token = token, token_type = "Bearer", expires_in = 300 });
            }

            if (uri.Host == OrderAddress.Host)
            {
                using var order = new HttpMessageInvoker(fixture.Order.Server.CreateHandler());
                request.RequestUri = new Uri(fixture.Order.Server.BaseAddress, uri.PathAndQuery);
                return await order.SendAsync(request, cancellationToken);
            }

            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (uri.Host == TenantMerchantAddress.Host && segments is ["internal", "v1", "tenants", var tenantSegment, "notification-recipients"])
            {
                // STUB of Tenant & Merchant: the Owners and Admins of the tenant, as its contract answers (Staff are never listed).
                stubs.CountRecipientsCall();
                if (stubs.RecipientsDown)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                var tenant = Guid.Parse(tenantSegment);
                if (stubs.IsTenantInactive(tenant))
                {
                    return Json(HttpStatusCode.NotFound, new { type = TenantNotFoundType, title = "The tenant was not found.", status = 404 });
                }

                var recipients = stubs.RecipientsOf(tenant).Select(member => new { subjectId = member.Subject, role = member.Role });
                return Json(HttpStatusCode.OK, new { tenantId = tenant, recipients });
            }

            if (uri.Host == StubServices.Identity.Host && segments is ["internal", "v1", "accounts", var accountSegment, "notification-address"])
            {
                // STUB of Identity: the verdict for the account, and its address only when deliverable.
                stubs.CountAddressCall();
                if (stubs.AddressesDown)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                return stubs.AddressOf(accountSegment) is { } email
                    ? Json(HttpStatusCode.OK, new { result = "Deliverable", email })
                    : Json(HttpStatusCode.OK, new { result = stubs.VerdictOf(accountSegment) });
            }

            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}

/// <summary>
/// <b>STUBS</b> of the two services the end-to-end suite does not host for Notification: Identity's notification address
/// (<c>GET /internal/v1/accounts/{id}/notification-address</c>) and Tenant &amp; Merchant's notification recipients
/// (<c>GET /internal/v1/tenants/{id}/notification-recipients</c>). They answer at the HTTP level in the documented shape,
/// per test: an account is deliverable unless a test marks it unverified or inactive; a tenant lists its Owners and Admins
/// (a Staff member is stored but never listed, as Tenant &amp; Merchant's contract does) unless it is marked inactive. They
/// prove nothing about the real Identity and Tenant &amp; Merchant, which have their own tests.
/// </summary>
public sealed class NotificationStubs
{
    private readonly ConcurrentDictionary<string, string> _verdicts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, string>> _members = new();
    private readonly ConcurrentDictionary<Guid, bool> _inactive = new();
    private int _recipientCalls;
    private int _addressCalls;

    public bool RecipientsDown { get; set; }

    public bool AddressesDown { get; set; }

    public int RecipientCalls => Volatile.Read(ref _recipientCalls);

    public int AddressCalls => Volatile.Read(ref _addressCalls);

    /// <summary>The email address of an account: the subject at <c>example.test</c>. Account subjects are GUIDs.</summary>
    public static string EmailOf(string subject) => $"{subject}@example.test";

    /// <summary>Marks the account <c>Unverified</c> or <c>Inactive</c>; <c>Deliverable</c> (the default) clears it.</summary>
    public void SetVerdict(string subject, string verdict)
    {
        if (verdict == "Deliverable")
        {
            _verdicts.TryRemove(subject, out _);
        }
        else
        {
            _verdicts[subject] = verdict;
        }
    }

    /// <summary>Makes <paramref name="subject"/> a member of the tenant with the role (<c>MerchantOwner</c>, <c>MerchantAdmin</c> or <c>MerchantStaff</c>).</summary>
    public void AddMember(Guid tenant, string subject, string role) => _members.GetOrAdd(tenant, _ => new(StringComparer.Ordinal))[subject] = role;

    public void SetTenantInactive(Guid tenant, bool inactive) => _inactive[tenant] = inactive;

    internal bool IsTenantInactive(Guid tenant) => _inactive.TryGetValue(tenant, out var inactive) && inactive;

    internal IEnumerable<(string Subject, string Role)> RecipientsOf(Guid tenant) =>
        _members.TryGetValue(tenant, out var members)
            ? members.Where(member => member.Value is "MerchantOwner" or "MerchantAdmin").Select(member => (member.Key, member.Value)).ToList()
            : [];

    internal string? AddressOf(string subject) => VerdictOf(subject) == "Deliverable" ? EmailOf(subject) : null;

    internal string VerdictOf(string subject) => _verdicts.TryGetValue(subject, out var verdict) ? verdict : "Deliverable";

    internal void CountRecipientsCall() => Interlocked.Increment(ref _recipientCalls);

    internal void CountAddressCall() => Interlocked.Increment(ref _addressCalls);
}

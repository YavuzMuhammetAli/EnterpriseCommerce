extern alias IdentityApi;
extern alias NotificationApi;

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.IdentityModel.Tokens;
using MimeKit;
using Serilog.Core;
using Serilog.Events;
using IdentityProgram = IdentityApi::Program;
using NotificationProgram = NotificationApi::Program;

namespace EnterpriseCommerce.SecurityEmail.EndToEndTests;

/// <summary>Captures every Serilog event of a host (registered as an <see cref="ILogEventSink"/> service).</summary>
public sealed class CapturedLogs : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();

    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);

    /// <summary>Every rendered message, exception and property value: everything a log sink could write.</summary>
    public IEnumerable<string> AllText() =>
        _events.SelectMany(logEvent => new[] { logEvent.RenderMessage(), logEvent.Exception?.ToString() ?? string.Empty }
            .Concat(logEvent.Properties.Values.Select(value => value.ToString())));
}

/// <summary>
/// The real Identity and the real Notification, in one process, each on its own throwaway SQL Server database
/// (<c>EC_TEST_SQLSERVER</c>). Identity authenticates to Notification with its own token endpoint (<c>private_key_jwt</c>,
/// the service client <c>svc-identity</c>), Notification validates that token against Identity's published keys, and Notification
/// sends through its real SMTP adapter to a scripted FAKE SMTP server (not a real provider).
/// </summary>
public class SecurityEmailFixture : IAsyncLifetime
{
    public const string Password = "Correct-Horse-Battery-9";
    public const string NewPassword = "Different-Staple-Lamp-7";
    public static readonly Uri IdentityAddress = new("https://localhost/");
    public static readonly Uri NotificationAddress = new("https://notification.test/");
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private static readonly Regex AntiforgeryField = new("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex LinkInMail = new(@"https://[^\s""<>]+/account/(?:confirm-email|reset-password)\?token=[^\s""<>]+", RegexOptions.Compiled);

    private readonly string? _server = Environment.GetEnvironmentVariable("EC_TEST_SQLSERVER");
    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private readonly string _keyPath = Path.Combine(Path.GetTempPath(), $"ec-e2e-{Guid.NewGuid():N}.pem");
    private readonly RSA _identityClientKey = RSA.Create(3072);
    private readonly string _keyId = Guid.NewGuid().ToString("N");
    private readonly ConcurrentQueue<int> _notificationStatuses = new();
    private int _failNext;
    private int _loseNextResponse;
    private HttpMessageInvoker? _identityInvoker;
    private HttpMessageInvoker? _notificationInvoker;

    internal FakeSmtpServer Smtp { get; private set; } = null!;

    public CapturedLogs IdentityLogs { get; } = new();

    public CapturedLogs NotificationLogs { get; } = new();

    public string IdentityDatabase { get; private set; } = string.Empty;

    public string NotificationDatabase { get; private set; } = string.Empty;

    public WebApplicationFactory<IdentityProgram> Identity { get; private set; } = null!;

    public WebApplicationFactory<NotificationProgram> Notification { get; private set; } = null!;

    /// <summary>The statuses Notification answered to Identity's handovers, in order.</summary>
    public IReadOnlyCollection<int> NotificationStatuses => _notificationStatuses;

    /// <summary>The link origin Notification allows. A different value makes Notification reject every link of Identity.</summary>
    protected virtual string AllowedLinkOrigin => "https://localhost";

    public bool IsAvailable => _server is { Length: > 0 };

    public void RequireAvailable()
    {
        if (IsAvailable)
        {
            return;
        }

        const string message = "End-to-end security-email test: set EC_TEST_SQLSERVER (docker compose --profile sqlserver).";
        if (string.Equals(Environment.GetEnvironmentVariable("EC_REQUIRE_INFRA_TESTS"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Fail($"EC_REQUIRE_INFRA_TESTS is set but the infrastructure is not configured. {message}");
        }

        Assert.Skip(message);
    }

    /// <summary>The next <paramref name="count"/> handovers fail as if Notification were not reachable (nothing reaches it).</summary>
    public void FailNextHandovers(int count) => Volatile.Write(ref _failNext, count);

    /// <summary>The next <paramref name="count"/> handovers reach Notification, but the answer is lost on the way back.</summary>
    public void LoseNextResponses(int count) => Volatile.Write(ref _loseNextResponse, count);

    public async ValueTask InitializeAsync()
    {
        if (!IsAvailable)
        {
            return;
        }

        await File.WriteAllTextAsync(_keyPath, _identityClientKey.ExportPkcs8PrivateKeyPem());
        Smtp = FakeSmtpServer.Start();
        IdentityDatabase = new SqlConnectionStringBuilder(_server) { InitialCatalog = $"ec_e2e_identity_{_suffix}" }.ConnectionString;
        NotificationDatabase = new SqlConnectionStringBuilder(_server) { InitialCatalog = $"ec_e2e_notification_{_suffix}" }.ConnectionString;

        Identity = StartIdentity();
        _ = Identity.Services;
        _identityInvoker = new HttpMessageInvoker(Identity.Server.CreateHandler());

        Notification = StartNotification();
        _ = Notification.Services;
        _notificationInvoker = new HttpMessageInvoker(Notification.Server.CreateHandler());
    }

    public async ValueTask DisposeAsync()
    {
        if (IsAvailable)
        {
            await Notification.DisposeAsync();
            await Identity.DisposeAsync();
            await Smtp.DisposeAsync();
            _identityInvoker?.Dispose();
            _notificationInvoker?.Dispose();
            await DropAsync(IdentityDatabase);
            await DropAsync(NotificationDatabase);
            File.Delete(_keyPath);
        }

        _identityClientKey.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>An Identity host on the fixture's database with the Notification integration configured. Callers may change the environment or add settings.</summary>
    public WebApplicationFactory<IdentityProgram> StartIdentity(Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<IdentityProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:IdentityDatabase", IdentityDatabase);
            builder.UseSetting("Identity:Database:ApplyMigrationsAtStartup", "true");
            builder.UseSetting("Identity:Issuer", IdentityAddress.AbsoluteUri);
            builder.UseSetting("Identity:RateLimits:CredentialRequestsPerMinute", "100000");
            builder.UseSetting("Serilog:MinimumLevel:Default", "Debug");
            builder.UseSetting("Identity:SecurityEmail:RetryBaseDelay", "00:00:00.020");

            var parameters = _identityClientKey.ExportParameters(includePrivateParameters: false);
            builder.UseSetting("Identity:Clients:0:ClientId", "svc-identity");
            builder.UseSetting("Identity:Clients:0:Kind", "Service");
            builder.UseSetting("Identity:Clients:0:JsonWebKeySet", JsonSerializer.Serialize(new
            {
                keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = _keyId, n = Base64UrlEncoder.Encode(parameters.Modulus), e = Base64UrlEncoder.Encode(parameters.Exponent) } },
            }));
            builder.UseSetting("Identity:Clients:0:ServiceScopes:0:Scope", "svc.notification.security-email");
            builder.UseSetting("Identity:Clients:0:ServiceScopes:0:Audience", "notification-api");

            builder.UseSetting("Identity:Notification:BaseAddress", NotificationAddress.AbsoluteUri);
            builder.UseSetting("Identity:Notification:TokenEndpoint", new Uri(IdentityAddress, "connect/token").AbsoluteUri);
            builder.UseSetting("Identity:Notification:Issuer", IdentityAddress.AbsoluteUri);
            builder.UseSetting("Identity:Notification:ClientId", "svc-identity");
            builder.UseSetting("Identity:Notification:PrivateKeyPath", _keyPath);
            configure?.Invoke(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILogEventSink>(IdentityLogs);

                // Identity's two outbound clients (its own token endpoint, and Notification) reach the in-process hosts.
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new Router(this)));
            });
        });

    /// <summary>A Notification host on the fixture's database and fake SMTP server.</summary>
    public WebApplicationFactory<NotificationProgram> StartNotification(Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<NotificationProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:NotificationDatabase", NotificationDatabase);
            builder.UseSetting("Notification:Database:ApplyMigrationsAtStartup", "true");
            builder.UseSetting("Notification:Authentication:Issuer", IdentityAddress.AbsoluteUri);
            builder.UseSetting("Notification:SecurityEmails:AllowedClientIds:0", "svc-identity");
            builder.UseSetting("Notification:SecurityEmails:AllowedLinkOrigins:0", AllowedLinkOrigin);
            builder.UseSetting("Notification:Email:Provider", "DevelopmentSink");
            builder.UseSetting("Notification:Email:Host", "127.0.0.1");
            builder.UseSetting("Notification:Email:Port", Smtp.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            builder.UseSetting("Notification:Email:Security", "None");
            builder.UseSetting("Notification:Email:FromAddress", "notifications@example.test");
            builder.UseSetting("Notification:Email:Timeout", "00:00:05");
            builder.UseSetting("Notification:Delivery:PollInterval", "00:00:00.100");
            builder.UseSetting("Notification:Delivery:LeaseDuration", "00:00:30");
            builder.UseSetting("Serilog:MinimumLevel:Default", "Debug");
            configure?.Invoke(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ILogEventSink>(NotificationLogs);
                foreach (var scheme in new[] { "customer", "merchant", "service" })
                {
                    services.Configure<JwtBearerOptions>(scheme, options => options.BackchannelHttpHandler = new IdentityBackChannel(this));
                }
            });
        });

    /// <summary>A browser of Identity: follows no redirects and keeps cookies.</summary>
    public HttpClient CreateBrowser() => Identity.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = IdentityAddress,
        AllowAutoRedirect = false,
        HandleCookies = true,
    });

    /// <summary>Loads an Identity page, then submits its form with the antiforgery token and a same-origin Origin header.</summary>
    public async Task<HttpResponseMessage> SubmitPageFormAsync(HttpClient browser, string pageUrl, Dictionary<string, string> fields)
    {
        var page = await browser.GetStringAsync(pageUrl, TestContext.Current.CancellationToken);
        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(AntiforgeryField.Match(page).Groups[1].Value);

        using var request = new HttpRequestMessage(HttpMethod.Post, pageUrl) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Add("Origin", "https://localhost");
        return await browser.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public async Task RegisterAsync(string email, string password = Password)
    {
        using var browser = CreateBrowser();
        using var response = await SubmitPageFormAsync(browser, "/account/register", new Dictionary<string, string>
        {
            ["Input.Email"] = email,
            ["Input.Password"] = password,
            ["Input.ConfirmPassword"] = password,
        });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    /// <summary>Submits the confirmation page (the link's path) with the token; returns the page body.</summary>
    public async Task<string> ConfirmAsync(HttpClient browser, Uri link, string token)
    {
        using var response = await SubmitPageFormAsync(browser, link.PathAndQuery, new Dictionary<string, string> { ["Token"] = token });
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Whether the password signs in on Identity's login page.</summary>
    public async Task<bool> PasswordWorksAsync(string email, string password)
    {
        using var browser = CreateBrowser();
        var page = await browser.GetStringAsync("/account/login", TestContext.Current.CancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/account/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Input.Email"] = email,
                ["Input.Password"] = password,
                ["ReturnUrl"] = string.Empty,
                ["__RequestVerificationToken"] = WebUtility.HtmlDecode(AntiforgeryField.Match(page).Groups[1].Value),
            }),
        };
        request.Headers.Add("Origin", "https://localhost");
        using var response = await browser.SendAsync(request, TestContext.Current.CancellationToken);
        return response.StatusCode == HttpStatusCode.Redirect;
    }

    /// <summary>Every email the fake SMTP server received for <paramref name="recipient"/>, parsed.</summary>
    public async Task<IReadOnlyList<MimeMessage>> MailsToAsync(string recipient)
    {
        var mails = new List<MimeMessage>();
        foreach (var raw in Smtp.Messages.ToArray())
        {
            using var stream = new MemoryStream(raw);
            var mime = await MimeMessage.LoadAsync(stream, TestContext.Current.CancellationToken);
            if (mime.To.Mailboxes.Any(m => string.Equals(m.Address, recipient, StringComparison.OrdinalIgnoreCase)))
            {
                mails.Add(mime);
            }
        }

        return mails;
    }

    /// <summary>Waits for <paramref name="count"/> emails to the recipient and returns them.</summary>
    public async Task<IReadOnlyList<MimeMessage>> WaitForMailsAsync(string recipient, int count = 1)
    {
        IReadOnlyList<MimeMessage> mails = [];
        await EventuallyAsync(
            async () =>
            {
                mails = await MailsToAsync(recipient);
                return mails.Count >= count;
            },
            $"{count} email(s) to the recipient reached the SMTP server");
        return mails;
    }

    /// <summary>The link and the raw token of a security email (the plain-text part).</summary>
    public static (Uri Link, string Token) LinkOf(MimeMessage mail)
    {
        var match = LinkInMail.Match(mail.TextBody ?? string.Empty);
        Assert.True(match.Success, "The email carries no security link.");
        var link = new Uri(WebUtility.HtmlDecode(match.Value));
        return (link, Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(link.Query)["token"].ToString());
    }

    public async Task<T> ScalarAsync<T>(string database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(database);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        return result is null or DBNull ? default! : (T)result;
    }

    public async Task ExecuteAsync(string database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(database);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public Task<string> UserIdAsync(string email) =>
        ScalarAsync<string>(IdentityDatabase, "SELECT Id FROM AspNetUsers WHERE NormalizedEmail = @e", ("@e", email.ToUpperInvariant()));

    public async Task<bool> IsConfirmedAsync(string email) =>
        await ScalarAsync<bool>(IdentityDatabase, "SELECT EmailConfirmed FROM AspNetUsers WHERE NormalizedEmail = @e", ("@e", email.ToUpperInvariant()));

    /// <summary>The user's deliveries at Identity, oldest first: the ID, the purpose, the status, the attempts and the failure category.</summary>
    public async Task<List<Dictionary<string, object?>>> DeliveriesAsync(string email)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var connection = new SqlConnection(IdentityDatabase);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT d.Id, d.Purpose, d.Status, d.AttemptCount, d.ErrorCategory FROM SecurityEmailDeliveries d JOIN AspNetUsers u ON u.Id = d.UserId WHERE u.NormalizedEmail = @e ORDER BY d.CreatedAt";
        command.Parameters.AddWithValue("@e", email.ToUpperInvariant());
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            rows.Add(Enumerable.Range(0, reader.FieldCount).ToDictionary(i => reader.GetName(i), i => reader.IsDBNull(i) ? null : reader.GetValue(i)));
        }

        return rows;
    }

    /// <summary>Waits until the user's <paramref name="index"/>-th delivery has a final status other than <c>Queued</c> and <c>Dispatching</c>.</summary>
    public async Task<Dictionary<string, object?>> WaitForFinalDeliveryAsync(string email, int index = 0)
    {
        Dictionary<string, object?>? final = null;
        await EventuallyAsync(
            async () =>
            {
                var deliveries = await DeliveriesAsync(email);
                final = deliveries.Count > index && (string?)deliveries[index]["Status"] is not (null or "Queued" or "Dispatching") ? deliveries[index] : null;
                return final is not null;
            },
            "the delivery reached a final status at Identity");
        return final!;
    }

    public Task<int> NotificationCountAsync(Guid deliveryId) =>
        ScalarAsync<int>(NotificationDatabase, "SELECT COUNT(*) FROM Notifications WHERE IdempotencyKey = @k", ("@k", $"security:svc-identity:{deliveryId:D}"));

    public Task<string?> NotificationStatusAsync(Guid deliveryId) =>
        ScalarAsync<string?>(NotificationDatabase, "SELECT Status FROM Notifications WHERE IdempotencyKey = @k", ("@k", $"security:svc-identity:{deliveryId:D}"));

    public async Task EventuallyAsync(Func<Task<bool>> condition, string description)
    {
        var expires = DateTimeOffset.UtcNow + Deadline;
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow >= expires)
            {
                Assert.Fail($"Not reached within {Deadline}: {description}.");
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private async Task DropAsync(string database)
    {
        SqlConnection.ClearAllPools();
        var name = new SqlConnectionStringBuilder(database).InitialCatalog;
        var master = new SqlConnectionStringBuilder(_server) { InitialCatalog = "master" }.ConnectionString;
        await using var connection = new SqlConnection(master);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @sql nvarchar(max) =
                N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@name) + N';';
            IF DB_ID(@name) IS NOT NULL EXEC (@sql);
            """;
        command.Parameters.AddWithValue("@name", name);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Identity's own outbound calls: its token endpoint (itself) and Notification, with the failures a test asks for.</summary>
    private sealed class Router(SecurityEmailFixture fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!string.Equals(request.RequestUri!.Host, NotificationAddress.Host, StringComparison.OrdinalIgnoreCase))
            {
                return await fixture._identityInvoker!.SendAsync(request, cancellationToken);
            }

            if (TryTake(ref fixture._failNext))
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "Notification is not reachable (test).");
            }

            var response = await fixture._notificationInvoker!.SendAsync(request, cancellationToken);
            fixture._notificationStatuses.Enqueue((int)response.StatusCode);
            if (TryTake(ref fixture._loseNextResponse))
            {
                response.Dispose();
                throw new HttpRequestException(HttpRequestError.ResponseEnded, "The answer was lost (test).");
            }

            return response;
        }

        private static bool TryTake(ref int counter)
        {
            while (true)
            {
                var current = Volatile.Read(ref counter);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref counter, current - 1, current) == current)
                {
                    return true;
                }
            }
        }
    }

    /// <summary>Notification's token validation fetches Identity's discovery document and keys from the in-process Identity.</summary>
    private sealed class IdentityBackChannel(SecurityEmailFixture fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fixture._identityInvoker!.SendAsync(request, cancellationToken);
    }
}

/// <summary>A fixture whose Notification allows another link origin, so it rejects every link Identity builds (a permanent 400).</summary>
public sealed class RejectingNotificationFixture : SecurityEmailFixture
{
    protected override string AllowedLinkOrigin => "https://other-origin.example.test";
}

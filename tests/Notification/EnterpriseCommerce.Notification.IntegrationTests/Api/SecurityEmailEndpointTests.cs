using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;

namespace EnterpriseCommerce.Notification.IntegrationTests.Api;

/// <summary>
/// <c>POST /internal/v1/security-emails</c> on the real host and a real database (ADR-042, NOTIFICATION_API_CONTRACT.md section 6):
/// the authorization matrix, every validation rule, the three answers of a repeat, the concurrent duplicate, the caches and the logs.
/// </summary>
public sealed class SecurityEmailEndpointTests(SecurityEmailApiFixture fixture) : IClassFixture<SecurityEmailApiFixture>
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static string Email() => $"ada-{Guid.NewGuid():N}@example.test";

    private static string Secret() => $"s3cr3t{Guid.NewGuid():N}";

    private string Unusable(string audience, bool unknownKey = false, bool expired = false) =>
        fixture.Tokens.CreateToken(new TokenSpec
        {
            Subject = "svc-identity",
            ClientId = "svc-identity",
            PrincipalType = "service",
            Audiences = [audience],
            Scope = SecurityEmailApiFixture.Scope,
            SignWithUnknownKey = unknownKey,
            ExpiresIn = expired ? TimeSpan.FromMinutes(-10) : TimeSpan.FromMinutes(5),
        });

    [Fact]
    public async Task OnlyAnAllowListedServiceClientWithTheScopeAndTheAudience_IsAccepted()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var deliveryId = Guid.CreateVersion7();
        var body = SecurityEmailApiFixture.Body(deliveryId, Email(), Secret());
        var key = deliveryId.ToString("D");

        // 401: no usable token for the route's scheme (no token, a user audience, another service audience, a bad signature).
        var unauthorized = new (string Name, string? Token)[]
        {
            ("no token", null),
            ("garbage", "not-a-token"),
            ("storefront token", fixture.CustomerToken("subject-1")),
            ("merchant token", fixture.MerchantToken("subject-1")),
            ("another service's audience", fixture.ServiceToken(audience: "order-api")),
            ("signed with an unknown key", Unusable("notification-api", unknownKey: true)),
            ("expired", Unusable("notification-api", expired: true)),
        };
        foreach (var (name, token) in unauthorized)
        {
            using var response = await SecurityEmailApiFixture.PostAsync(client, token, body, key);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{name}: expected 401, got {(int)response.StatusCode}.");
        }

        // 403: a token of the route's own audience that is not an allowed caller.
        var forbidden = new (string Name, string Token)[]
        {
            ("the wrong scope", fixture.ServiceToken(scope: "svc.inventory.reservations")),
            ("no scope", fixture.ServiceToken(scope: null)),
            ("a client outside the allow-list", fixture.ServiceToken(client: "svc-other")),
            ("a user token of the service audience", fixture.ServiceToken(client: "bff-merchant", principalType: "user")),
            ("a user principal named like the allowed client", fixture.ServiceToken(principalType: "user")),
        };
        foreach (var (name, token) in forbidden)
        {
            using var response = await SecurityEmailApiFixture.PostAsync(client, token, body, key);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{name}: expected 403, got {(int)response.StatusCode}.");
        }

        Assert.Equal(0, await fixture.RowCountAsync(deliveryId));

        using var accepted = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, key);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(1, await fixture.RowCountAsync(deliveryId));
    }

    [Fact]
    public async Task TheNotificationKey_IsBuiltFromTheCallersTokenAndNeverFromTheBody()
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateFactory(configure: builder =>
        {
            SecurityEmailApiFixture.Configure(builder);
            builder.UseSetting("Notification:SecurityEmails:AllowedClientIds:1", "svc-second");
        });
        using var client = factory.CreateClient();
        var deliveryId = Guid.CreateVersion7();
        var body = SecurityEmailApiFixture.Body(deliveryId, Email(), Secret());

        using var first = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, deliveryId.ToString("D"));
        using var second = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(client: "svc-second"), body, deliveryId.ToString("D"));

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE IdempotencyKey = @k", ("@k", $"security:svc-second:{deliveryId:D}")));
    }

    [Fact]
    public async Task ANewRequest_Is202_WithThePendingNotification_NoStore_AndWakesTheWorkerOnce()
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateObservedFactory();
        using var client = factory.CreateClient();
        var before = fixture.Wake.Count;
        var deliveryId = Guid.CreateVersion7();
        var body = SecurityEmailApiFixture.Body(deliveryId, Email(), Secret());

        using var response = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, deliveryId.ToString("D"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        SecurityEmailApiFixture.AssertNoStore(response);
        var json = await SecurityEmailApiFixture.JsonAsync(response);
        Assert.Equal("Pending", json.GetProperty("status").GetString());
        var id = json.GetProperty("notificationId").GetGuid();
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Id = @id AND Status = 'Pending'", ("@id", id)));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProtectedContents WHERE NotificationId = @id", ("@id", id)));
        Assert.Equal(before + 1, fixture.Wake.Count);

        // A replay does not wake the worker again: nothing new exists.
        using var replay = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, deliveryId.ToString("D"));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(before + 1, fixture.Wake.Count);
    }

    [Fact]
    public async Task ARepeatWithTheSameContent_Is200WithTheSameBodyAndTheCurrentStatus_AndNeverAddsARow()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var deliveryId = Guid.CreateVersion7();
        var body = SecurityEmailApiFixture.Body(deliveryId, Email(), Secret());
        var key = deliveryId.ToString("D");

        using var first = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, key);
        var firstJson = await SecurityEmailApiFixture.JsonAsync(first);
        using var replay = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, key);
        var replayJson = await SecurityEmailApiFixture.JsonAsync(replay);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        SecurityEmailApiFixture.AssertNoStore(replay);
        Assert.Equal(firstJson.GetRawText(), replayJson.GetRawText());

        // After a terminal state the content is gone, the row and its fingerprint stay: the repeat still answers 200, with that status.
        var id = firstJson.GetProperty("notificationId").GetGuid();
        await fixture.Database.ExecuteAsync(
            "DELETE FROM ProtectedContents WHERE NotificationId = @id; UPDATE Notifications SET Status = 'Sent', SentAt = SYSDATETIMEOFFSET(), CompletedAt = SYSDATETIMEOFFSET() WHERE Id = @id",
            ("@id", id));
        using var afterwards = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, key);
        Assert.Equal(HttpStatusCode.OK, afterwards.StatusCode);
        Assert.Equal("Sent", (await SecurityEmailApiFixture.JsonAsync(afterwards)).GetProperty("status").GetString());
        Assert.Equal(1, await fixture.RowCountAsync(deliveryId));
    }

    [Fact]
    public async Task TheSameKeyWithDifferentContent_Is422IdempotencyKeyReuse_NeverConflict_AndChangesNothing()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var deliveryId = Guid.CreateVersion7();
        var key = deliveryId.ToString("D");
        var recipient = Email();
        using var first = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), SecurityEmailApiFixture.Body(deliveryId, recipient, Secret()), key);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);

        var different = new[]
        {
            SecurityEmailApiFixture.Body(deliveryId, recipient, Secret()),
            SecurityEmailApiFixture.Body(deliveryId, Email(), Secret()),
            SecurityEmailApiFixture.Body(deliveryId, recipient, Secret(), purpose: "PasswordReset"),
        };
        foreach (var body in different)
        {
            using var reuse = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, key);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, reuse.StatusCode);
            Assert.NotEqual(HttpStatusCode.Conflict, reuse.StatusCode);
            SecurityEmailApiFixture.AssertNoStore(reuse);
            var problem = await SecurityEmailApiFixture.JsonAsync(reuse);
            Assert.EndsWith("/idempotency-key-reuse", problem.GetProperty("type").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain(recipient, problem.GetRawText(), StringComparison.Ordinal);
        }

        // The same content with an expiry is also different content.
        var withExpiry = SecurityEmailApiFixture.Body(deliveryId, recipient, "x");
        withExpiry["expiresAtUtc"] = DateTimeOffset.UtcNow.AddHours(1);
        using var expiring = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), withExpiry, key);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, expiring.StatusCode);
        Assert.Equal(1, await fixture.RowCountAsync(deliveryId));
    }

    [Fact]
    public async Task ConcurrentIdenticalRequests_CreateOneRow_AnswerOne202AndTheRest200()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var deliveryId = Guid.CreateVersion7();
        var body = SecurityEmailApiFixture.Body(deliveryId, Email(), Secret());
        var token = fixture.ServiceToken();

        var statuses = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(
            async () =>
            {
                using var response = await SecurityEmailApiFixture.PostAsync(client, token, body, deliveryId.ToString("D"));
                return response.StatusCode;
            },
            Ct)));

        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.Accepted));
        Assert.Equal(15, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(1, await fixture.RowCountAsync(deliveryId));
    }

    private const string Good = "https://accounts.example.test/account/confirm-email?token=t";

    public static TheoryData<string, string> InvalidMembers() => new()
    {
        { "purpose", $$"""{"deliveryId":"{ID}","purpose":"Newsletter","recipient":"a@example.test","link":"{{Good}}"}""" },
        { "purpose", $$"""{"deliveryId":"{ID}","purpose":"emailconfirmation","recipient":"a@example.test","link":"{{Good}}"}""" },
        { "purpose", $$"""{"deliveryId":"{ID}","recipient":"a@example.test","link":"{{Good}}"}""" },
        { "recipient", $$"""{"deliveryId":"{ID}","purpose":"EmailConfirmation","link":"{{Good}}"}""" },
        { "recipient", $$"""{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"not-an-address","link":"{{Good}}"}""" },
        { "recipient", $$"""{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"Ada <a@example.test>","link":"{{Good}}"}""" },
        { "recipient", $$"""{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test, b@example.test","link":"{{Good}}"}""" },
        { "link", """{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test"}""" },
        { "link", """{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test","link":"http://accounts.example.test/account/confirm-email?token=t"}""" },
        { "link", """{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test","link":"https://evil.example.test/account/confirm-email?token=t"}""" },
        { "link", """{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test","link":"https://accounts.example.test:8443/account/confirm-email?token=t"}""" },
        { "link", """{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test","link":"https://accounts.example.test/account/reset-password?token=t"}""" },
        { "link", """{"deliveryId":"{ID}","purpose":"PasswordReset","recipient":"a@example.test","link":"https://accounts.example.test/account/confirm-email?token=t"}""" },
        { "link", """{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test","link":"https://user:pw@accounts.example.test/account/confirm-email?token=t"}""" },
        { "link", """{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test","link":"/account/confirm-email?token=t"}""" },
        { "link", """{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test","link":"https://accounts.example.test/account/confirm-email?token=t#frag"}""" },
        { "expiresAtUtc", """{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test","link":"https://accounts.example.test/account/confirm-email?token=t","expiresAtUtc":"2020-01-01T00:00:00Z"}""" },
    };

    [Theory]
    [MemberData(nameof(InvalidMembers))]
    public async Task AnInvalidMember_Is400ValidationFailed_NamingTheMember_AndWritesNothing(string member, string template)
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var deliveryId = Guid.CreateVersion7();
        var json = template.Replace("{ID}", deliveryId.ToString("D"), StringComparison.Ordinal);

        using var response = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), new { }, deliveryId.ToString("D"), rawJson: json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        SecurityEmailApiFixture.AssertNoStore(response);
        var problem = await SecurityEmailApiFixture.JsonAsync(response);
        Assert.EndsWith("/validation-failed", problem.GetProperty("type").GetString(), StringComparison.Ordinal);
        Assert.True(problem.GetProperty("errors").TryGetProperty(member, out _), $"errors should name '{member}': {problem.GetRawText()}");
        Assert.DoesNotContain("example.test", problem.GetProperty("errors").GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await fixture.RowCountAsync(deliveryId));
    }

    [Fact]
    public async Task AnEmptyDeliveryId_Is400()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var json = $$"""{"deliveryId":"00000000-0000-0000-0000-000000000000","purpose":"EmailConfirmation","recipient":"a@example.test","link":"{{Good}}"}""";

        using var response = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), new { }, Guid.Empty.ToString("D"), rawJson: json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await SecurityEmailApiFixture.JsonAsync(response)).GetProperty("errors").TryGetProperty("deliveryId", out _));
    }

    [Fact]
    public async Task TheIdempotencyKey_IsRequired_WellFormed_AndEqualToTheDeliveryId()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var deliveryId = Guid.CreateVersion7();
        var body = SecurityEmailApiFixture.Body(deliveryId, Email(), Secret());

        foreach (var key in new string?[] { null, "not-a-guid", Guid.CreateVersion7().ToString("D") })
        {
            using var response = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, key);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True((await SecurityEmailApiFixture.JsonAsync(response)).GetProperty("errors").TryGetProperty("Idempotency-Key", out _));
        }

        Assert.Equal(0, await fixture.RowCountAsync(deliveryId));
    }

    [Theory]
    [InlineData("""{"deliveryId":"{ID}","purpose":"EmailConfirmation","recipient":"a@example.test","link":"https://accounts.example.test/account/confirm-email?token=t","extra":1}""")]
    [InlineData("""{"deliveryId":"not-a-guid","purpose":"EmailConfirmation","recipient":"a@example.test","link":"https://accounts.example.test/account/confirm-email?token=t"}""")]
    [InlineData("""{"deliveryId":"{ID}","purpose":5,"recipient":"a@example.test","link":"https://accounts.example.test/account/confirm-email?token=t"}""")]
    [InlineData("{ not json")]
    [InlineData("")]
    public async Task AMalformedBodyOrAnUnknownMember_Is400(string template)
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var deliveryId = Guid.CreateVersion7();

        using var response = await SecurityEmailApiFixture.PostAsync(
            client, fixture.ServiceToken(), new { }, deliveryId.ToString("D"), rawJson: template.Replace("{ID}", deliveryId.ToString("D"), StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await fixture.RowCountAsync(deliveryId));
    }

    [Fact]
    public async Task AFutureExpiry_IsAccepted_AndBoundsTheNotificationsAge()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var deliveryId = Guid.CreateVersion7();
        var body = SecurityEmailApiFixture.Body(deliveryId, Email(), Secret());
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(20);
        body["expiresAtUtc"] = expiresAt;

        using var response = await SecurityEmailApiFixture.PostAsync(client, fixture.ServiceToken(), body, deliveryId.ToString("D"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var row = (await fixture.Database.RowsAsync("SELECT ExpiresAt FROM Notifications WHERE IdempotencyKey = @k", ("@k", $"security:{SecurityEmailApiFixture.Client}:{deliveryId:D}"))).Single();
        Assert.InRange(((DateTimeOffset)row["ExpiresAt"]!).ToUniversalTime(), expiresAt.AddSeconds(-2), expiresAt.AddSeconds(2));
    }

    [Fact]
    public async Task EveryAnswer_NeverLogsTheRecipientTheLinkOrTheBody_AndCountsTheOutcome()
    {
        fixture.RequireAvailable();
        var outcomes = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == NotificationMetrics.MeterName && instrument.Name == "notification.security_email.handovers")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                lock (outcomes)
                {
                    outcomes.Add($"{tag.Key}={tag.Value}");
                }
            }
        });
        listener.Start();

        await using var factory = fixture.CreateFactory(configure: SecurityEmailApiFixture.Configure);
        using var client = factory.CreateClient();
        var recipient = Email();
        var secret = Secret();
        var deliveryId = Guid.CreateVersion7();
        var key = deliveryId.ToString("D");
        var body = SecurityEmailApiFixture.Body(deliveryId, recipient, secret);
        var token = fixture.ServiceToken();

        (await SecurityEmailApiFixture.PostAsync(client, token, body, key)).Dispose();
        (await SecurityEmailApiFixture.PostAsync(client, token, body, key)).Dispose();
        (await SecurityEmailApiFixture.PostAsync(client, token, SecurityEmailApiFixture.Body(deliveryId, recipient, secret + "x"), key)).Dispose();
        var invalid = SecurityEmailApiFixture.Body(Guid.CreateVersion7(), recipient, secret);
        invalid["link"] = $"https://evil.example.test/account/confirm-email?token={secret}";
        (await SecurityEmailApiFixture.PostAsync(client, token, invalid, ((Guid)invalid["deliveryId"]!).ToString("D"))).Dispose();
        (await SecurityEmailApiFixture.PostAsync(client, "not-a-token", body, key)).Dispose();

        var text = fixture.Logs.AllText().ToList();
        Assert.NotEmpty(text);
        Assert.DoesNotContain(text, t => t.Contains(recipient, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(text, t => t.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(text, t => t.Contains("account/confirm-email", StringComparison.Ordinal));

        lock (outcomes)
        {
            foreach (var outcome in new[] { "accepted", "replayed", "key-reuse", "invalid" })
            {
                Assert.Contains($"outcome={outcome}", outcomes);
            }
        }
    }
}

/// <summary>
/// The 8 KiB body limit, on real Kestrel: the in-memory test server does not enforce body size limits. As in Cart and
/// Catalog, the 413 contract is tested with bodies whose only fault is their size: a declared oversized body, and a chunked
/// body that is valid JSON up to the limit (leading white space).
/// </summary>
public sealed class SecurityEmailBodyLimitTests : IAsyncLifetime
{
    private const int Limit = 8 * 1024;

    private readonly SecurityEmailApiFixture _fixture = new();
    private WebApplicationFactory<Program>? _factory;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        if (_fixture.Database.IsConfigured)
        {
            _factory = _fixture.CreateFactory(configure: SecurityEmailApiFixture.Configure);
            _factory.UseKestrel(0);
            _factory.StartServer();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task AnOversizedBody_Is413_AndABodyUnderTheLimitIsAccepted()
    {
        _fixture.RequireAvailable();
        using var client = _factory!.CreateClient();

        // The host may bind a wildcard address (a container sets ASPNETCORE_HTTP_PORTS): talk to its port on loopback.
        client.BaseAddress = new Uri($"http://127.0.0.1:{client.BaseAddress!.Port}/");
        var token = _fixture.ServiceToken();
        var deliveryId = Guid.CreateVersion7();
        var key = deliveryId.ToString("D");
        var json = JsonSerializer.Serialize(SecurityEmailApiFixture.Body(deliveryId, "ada@example.test", "t0k3n"));

        using var declared = await Send(client, token, key, new ByteArrayContent(new byte[Limit + 1]));
        using var chunkedRequest = new HttpRequestMessage(HttpMethod.Post, "/internal/v1/security-emails")
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string(' ', Limit) + json))),
        };
        chunkedRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        chunkedRequest.Headers.TransferEncodingChunked = true;
        chunkedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        chunkedRequest.Headers.Add("Idempotency-Key", key);
        using var chunked = await client.SendAsync(chunkedRequest, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declared.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunked.StatusCode);
        Assert.Equal(0, await _fixture.RowCountAsync(deliveryId));

        using var small = await Send(client, token, key, new StringContent(new string(' ', Limit - json.Length - 10) + json, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, small.StatusCode);
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, string token, string key, HttpContent content)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/v1/security-emails") { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}

/// <summary>The intake's configuration is validated at startup (ADR-042 section 2).</summary>
public sealed class SecurityEmailConfigurationTests(SecurityEmailApiFixture fixture) : IClassFixture<SecurityEmailApiFixture>
{
    [Theory]
    [InlineData("Notification:SecurityEmails:AllowedClientIds:0", "bff-merchant")]
    [InlineData("Notification:SecurityEmails:AllowedClientIds:0", "svc-")]
    [InlineData("Notification:SecurityEmails:AllowedLinkOrigins:0", "http://accounts.example.test")]
    [InlineData("Notification:SecurityEmails:AllowedLinkOrigins:0", "https://accounts.example.test/account")]
    [InlineData("Notification:SecurityEmails:AllowedLinkOrigins:0", "accounts.example.test")]
    public void AnInvalidEntry_RefusesToStart(string setting, string value)
    {
        using var factory = fixture.CreateFactory(configure: builder =>
        {
            SecurityEmailApiFixture.Configure(builder);
            builder.UseSetting(setting, value);
        });

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Notification:SecurityEmails", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithNoAllowListedClient_EveryCallerIsRefused()
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateFactory(configure: builder => builder.UseSetting("Notification:SecurityEmails:AllowedLinkOrigins:0", SecurityEmailApiFixture.Origin));
        using var client = factory.CreateClient();
        var deliveryId = Guid.CreateVersion7();

        using var response = await SecurityEmailApiFixture.PostAsync(
            client, fixture.ServiceToken(), SecurityEmailApiFixture.Body(deliveryId, "a@example.test", "t"), deliveryId.ToString("D"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}

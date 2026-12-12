using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;

namespace EnterpriseCommerce.Notification.IntegrationTests.Api;

/// <summary>
/// <c>GET</c> and <c>PUT /api/v1/notifications/preferences</c> on the real host and a real database (NOTIFICATION_API_CONTRACT.md
/// section 4): the authorization matrix, the tag, the order of checks, the audit and the scheme isolation.
/// </summary>
public sealed class PreferenceApiTests(PublicApiFixture fixture) : IClassFixture<PublicApiFixture>
{
    private const string Prefs = "/api/v1/notifications/preferences";
    private const string Optional = "MerchantOrderActivity";
    private const string Off = "{\"enabled\":false}";
    private const string On = "{\"enabled\":true}";

    private static JsonElement Category(JsonElement body, string name) =>
        body.GetProperty("categories").EnumerateArray().Single(c => c.GetProperty("category").GetString() == name);

    private async Task<int> AuditCountAsync(string subject) =>
        await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM PreferenceChanges WHERE Subject = @s", ("@s", subject));

    [Fact]
    public async Task Read_ListsEveryCategory_WithADefaultAndAStableTag()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var token = fixture.CustomerToken(PublicApiFixture.NewSubject());

        using var first = await PublicApiFixture.GetAsync(client, Prefs, token);
        using var second = await PublicApiFixture.GetAsync(client, Prefs, token);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("\"0\"", PublicApiFixture.ETagOf(first));
        Assert.Equal(PublicApiFixture.ETagOf(first), PublicApiFixture.ETagOf(second));
        PublicApiFixture.AssertNoStore(first);
        var body = await PublicApiFixture.JsonAsync(first);
        Assert.Equal(["Security", "OrderUpdates", Optional], body.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("category").GetString()));
        Assert.Equal((true, true), (Category(body, "Security").GetProperty("mandatory").GetBoolean(), Category(body, "Security").GetProperty("enabled").GetBoolean()));
        Assert.Equal((true, true), (Category(body, "OrderUpdates").GetProperty("mandatory").GetBoolean(), Category(body, "OrderUpdates").GetProperty("enabled").GetBoolean()));
        Assert.Equal((false, true), (Category(body, Optional).GetProperty("mandatory").GetBoolean(), Category(body, Optional).GetProperty("enabled").GetBoolean()));
    }

    [Fact]
    public async Task BothUserAudiences_AreAccepted_AndNothingElse()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var subject = PublicApiFixture.NewSubject();
        var service = fixture.Tokens.CreateToken(new TokenSpec { Audiences = ["notification-api"], Scope = "svc.notification.security-email" });
        var storefrontService = fixture.Tokens.CreateToken(new TokenSpec { Audiences = ["ec-storefront"], Scope = "openid" });
        var merchantService = fixture.Tokens.CreateToken(new TokenSpec { Audiences = ["ec-merchant"], Scope = "openid" });

        foreach (var token in new[] { fixture.CustomerToken(subject), fixture.MerchantToken(subject) })
        {
            using var read = await PublicApiFixture.GetAsync(client, Prefs, token);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        var unauthorized = new (string Name, string? Token)[]
        {
            ("no token", null),
            ("a service token of Notification's audience", service),
            ("another audience", fixture.Tokens.CreateToken(TokenSpec.Customer(subject) with { Audiences = ["ec-other"] })),
            ("an unknown signing key", fixture.Tokens.CreateToken(TokenSpec.User(subject) with { SignWithUnknownKey = true })),
            ("expired", fixture.Tokens.CreateToken(TokenSpec.Customer(subject) with { ExpiresIn = TimeSpan.FromMinutes(-10) })),
        };
        var forbidden = new (string Name, string Token)[]
        {
            ("a service principal with the storefront audience", storefrontService),
            ("a service principal with the merchant audience", merchantService),
            ("a svc- client with a user principal", fixture.Tokens.CreateToken(TokenSpec.User(subject) with { ClientId = "svc-order" })),
        };

        foreach (var (name, token) in unauthorized)
        {
            using var read = await PublicApiFixture.GetAsync(client, Prefs, token);
            using var write = await PublicApiFixture.PutAsync(client, Optional, token, Off, "\"0\"");
            Assert.True(read.StatusCode == HttpStatusCode.Unauthorized && write.StatusCode == HttpStatusCode.Unauthorized, $"{name}: expected 401, got {(int)read.StatusCode} and {(int)write.StatusCode}.");
            PublicApiFixture.AssertNoStore(write);
        }

        foreach (var (name, token) in forbidden)
        {
            using var read = await PublicApiFixture.GetAsync(client, Prefs, token);
            using var write = await PublicApiFixture.PutAsync(client, Optional, token, Off, "\"0\"");
            Assert.True(read.StatusCode == HttpStatusCode.Forbidden && write.StatusCode == HttpStatusCode.Forbidden, $"{name}: expected 403, got {(int)read.StatusCode} and {(int)write.StatusCode}.");
        }

        Assert.Equal(0, await AuditCountAsync(subject));
    }

    [Fact]
    public async Task AChange_NeedsTheCurrentTag_MovesIt_AndIsAudited()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var subject = PublicApiFixture.NewSubject();
        var token = fixture.CustomerToken(subject);

        using var changed = await PublicApiFixture.PutAsync(client, Optional, token, Off, "\"0\"", "corr-pref-77");
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("\"1\"", PublicApiFixture.ETagOf(changed));
        PublicApiFixture.AssertNoStore(changed);
        Assert.False(Category(await PublicApiFixture.JsonAsync(changed), Optional).GetProperty("enabled").GetBoolean());

        var audit = Assert.Single(await fixture.Database.RowsAsync("SELECT * FROM PreferenceChanges WHERE Subject = @s", ("@s", subject)));
        Assert.Equal((Optional, true, false, "corr-pref-77"), ((string)audit["Category"]!, (bool)audit["OldValue"]!, (bool)audit["NewValue"]!, (string)audit["CorrelationId"]!));

        using var read = await PublicApiFixture.GetAsync(client, Prefs, token);
        Assert.Equal("\"1\"", PublicApiFixture.ETagOf(read));
        Assert.False(Category(await PublicApiFixture.JsonAsync(read), Optional).GetProperty("enabled").GetBoolean());

        // The same value again with the current tag: a no-op. 200, the tag unchanged, no new audit row.
        using var repeat = await PublicApiFixture.PutAsync(client, Optional, token, Off, "\"1\"");
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("\"1\"", PublicApiFixture.ETagOf(repeat));
        Assert.Equal(1, await AuditCountAsync(subject));

        using var back = await PublicApiFixture.PutAsync(client, Optional, token, On, "\"1\"");
        Assert.Equal("\"2\"", PublicApiFixture.ETagOf(back));
        Assert.Equal(2, await AuditCountAsync(subject));

        // The stale tag is refused, and nothing is written.
        using var stale = await PublicApiFixture.PutAsync(client, Optional, token, Off, "\"1\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.EndsWith("/notification/precondition-failed", (await PublicApiFixture.JsonAsync(stale)).GetProperty("type").GetString());
        Assert.Equal(2, await AuditCountAsync(subject));
    }

    [Fact]
    public async Task TheIfMatchHeader_IsRequired_AndAMalformedOneIsStale()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var subject = PublicApiFixture.NewSubject();
        var token = fixture.CustomerToken(subject);

        using var missing = await PublicApiFixture.PutAsync(client, Optional, token, Off, null);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        Assert.EndsWith("/notification/precondition-required", (await PublicApiFixture.JsonAsync(missing)).GetProperty("type").GetString());
        PublicApiFixture.AssertNoStore(missing);

        foreach (var tag in new[] { "*", "W/\"0\"", "0", "\"\"", "\"abc\"", "\"-1\"", "\"0\", \"1\"", "\"99999999999999999999\"", "\"0.5\"" })
        {
            using var response = await PublicApiFixture.PutAsync(client, Optional, token, Off, tag);
            Assert.True(response.StatusCode == HttpStatusCode.PreconditionFailed, $"If-Match {tag}: expected 412, got {(int)response.StatusCode}.");
        }

        using var wrongVersion = await PublicApiFixture.PutAsync(client, Optional, token, Off, "\"7\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, wrongVersion.StatusCode);
        Assert.Equal(0, await AuditCountAsync(subject));
    }

    [Fact]
    public async Task TheChecksRunInTheContractsOrder()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var subject = PublicApiFixture.NewSubject();
        var token = fixture.CustomerToken(subject);

        // A mandatory category is 409 whatever the value and whatever the tag, even without If-Match.
        foreach (var category in new[] { "Security", "OrderUpdates" })
        {
            foreach (var (json, tag) in new (string, string?)[] { (Off, null), (On, "\"0\""), (Off, "\"99\""), (Off, "*") })
            {
                using var response = await PublicApiFixture.PutAsync(client, category, token, json, tag);
                Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{category} {json} If-Match {tag}: expected 409, got {(int)response.StatusCode}.");
                Assert.EndsWith("/notification/category-mandatory", (await PublicApiFixture.JsonAsync(response)).GetProperty("type").GetString());
            }
        }

        // An unknown category is 404 (names are exact and case-sensitive), before the mandatory and precondition rules.
        foreach (var category in new[] { "Marketing", "securityx", "merchantorderactivity", "0", "OrderUpdates%20" })
        {
            using var response = await PublicApiFixture.PutAsync(client, category, token, Off, null);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{category}: expected 404, got {(int)response.StatusCode}.");
            Assert.EndsWith("/notification/category-not-found", (await PublicApiFixture.JsonAsync(response)).GetProperty("type").GetString());
        }

        // The body is validated before the mandatory rule, the precondition and the database.
        foreach (var json in new[] { "{}", "{\"enabled\":null}", "{\"enabled\":\"yes\"}", "{\"enabled\":1}", "{\"enabled\":false,\"extra\":1}", "[]", "not json", string.Empty })
        {
            using var response = await PublicApiFixture.PutAsync(client, Optional, token, json, "\"0\"");
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{json}: expected 400, got {(int)response.StatusCode}.");
            PublicApiFixture.AssertNoStore(response);
        }

        using var noBody = await PublicApiFixture.SendAsync(client, HttpMethod.Put, $"{Prefs}/{Optional}", token, ifMatch: "\"0\"");
        Assert.True(noBody.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType, $"A body without a JSON content type: got {(int)noBody.StatusCode}.");

        Assert.Equal(0, await AuditCountAsync(subject));
    }

    [Fact]
    public async Task ConcurrentChangesWithTheSameTag_OneWins_AndTheOthersAreStale()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var subject = PublicApiFixture.NewSubject();
        var token = fixture.CustomerToken(subject);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var response = await PublicApiFixture.PutAsync(client, Optional, token, Off, "\"0\"");
            return response.StatusCode;
        }));

        Assert.Equal(1, responses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(7, responses.Count(s => s == HttpStatusCode.PreconditionFailed));
        Assert.Equal(1, await AuditCountAsync(subject));
        using var read = await PublicApiFixture.GetAsync(client, Prefs, token);
        Assert.Equal("\"1\"", PublicApiFixture.ETagOf(read));
    }

    [Fact]
    public async Task Preferences_AreBySubject_AndEachSchemeNamesTheSameSubject()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var (alice, bob) = (PublicApiFixture.NewSubject(), PublicApiFixture.NewSubject());

        // A merchant token changes the subject's preference, and the same subject's storefront token reads it.
        using var changed = await PublicApiFixture.PutAsync(client, Optional, fixture.MerchantToken(alice), Off, "\"0\"");
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        using var asCustomer = await PublicApiFixture.GetAsync(client, Prefs, fixture.CustomerToken(alice));
        Assert.False(Category(await PublicApiFixture.JsonAsync(asCustomer), Optional).GetProperty("enabled").GetBoolean());
        Assert.Equal("\"1\"", PublicApiFixture.ETagOf(asCustomer));

        // Another subject is untouched, whichever scheme it uses.
        foreach (var token in new[] { fixture.CustomerToken(bob), fixture.MerchantToken(bob) })
        {
            using var other = await PublicApiFixture.GetAsync(client, Prefs, token);
            Assert.True(Category(await PublicApiFixture.JsonAsync(other), Optional).GetProperty("enabled").GetBoolean());
            Assert.Equal("\"0\"", PublicApiFixture.ETagOf(other));
        }

        // A merchant token never reads a customer's history.
        using var history = await PublicApiFixture.GetAsync(client, "/api/v1/notifications", fixture.MerchantToken(alice));
        Assert.Equal(HttpStatusCode.Unauthorized, history.StatusCode);
    }

    [Fact]
    public async Task ThePreferenceRoute_IsNotTakenForAHistoryId_AndTheOtherWayRound()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var token = fixture.CustomerToken(PublicApiFixture.NewSubject());

        using var history = await PublicApiFixture.GetAsync(client, "/api/v1/notifications", token);
        using var preferences = await PublicApiFixture.GetAsync(client, Prefs, token);

        Assert.True((await PublicApiFixture.JsonAsync(history)).TryGetProperty("items", out _));
        Assert.True((await PublicApiFixture.JsonAsync(preferences)).TryGetProperty("categories", out _));

        // Methods the contract does not define.
        using var post = await PublicApiFixture.SendAsync(client, HttpMethod.Post, Prefs, token, "{}");
        using var delete = await PublicApiFixture.SendAsync(client, HttpMethod.Delete, $"/api/v1/notifications/{Guid.NewGuid()}", token);
        Assert.True(post.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden, $"POST: got {(int)post.StatusCode}.");
        Assert.True(delete.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.Forbidden, $"DELETE: got {(int)delete.StatusCode}.");
    }
}

/// <summary>
/// The 64 KiB body limit of the public routes, on real Kestrel: the in-memory test server does not enforce body size limits. A
/// declared oversized body and a chunked body whose only fault is its size (leading white space before valid JSON) answer 413.
/// </summary>
public sealed class PublicApiBodyLimitTests : IAsyncLifetime
{
    private const int Limit = 64 * 1024;

    private readonly PublicApiFixture _fixture = new();
    private WebApplicationFactory<Program>? _factory;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        if (_fixture.Database.IsConfigured)
        {
            _factory = _fixture.CreateFactory(configure: PublicApiFixture.Configure);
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
    public async Task AnOversizedBody_Is413_AndABodyUnderTheLimitIsRead()
    {
        _fixture.RequireAvailable();
        using var client = _factory!.CreateClient();
        client.BaseAddress = new Uri($"http://127.0.0.1:{client.BaseAddress!.Port}/");
        var token = _fixture.CustomerToken(PublicApiFixture.NewSubject());
        const string json = "{\"enabled\":false}";

        using var declared = await PublicApiFixture.PutAsync(client, "MerchantOrderActivity", token, new string(' ', Limit) + json, "\"0\"");
        using var chunkedRequest = new HttpRequestMessage(HttpMethod.Put, "/api/v1/notifications/preferences/MerchantOrderActivity")
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(new string(' ', Limit) + json))),
        };
        chunkedRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        chunkedRequest.Headers.TransferEncodingChunked = true;
        chunkedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        chunkedRequest.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        using var chunked = await client.SendAsync(chunkedRequest, TestContext.Current.CancellationToken);
        using var small = await PublicApiFixture.PutAsync(client, "MerchantOrderActivity", token, json, "\"0\"");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declared.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunked.StatusCode);
        PublicApiFixture.AssertNoStore(declared);
        Assert.Equal(HttpStatusCode.OK, small.StatusCode);
    }
}

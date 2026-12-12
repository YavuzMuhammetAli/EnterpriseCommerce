using System.Net;
using System.Text.Json;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Notification.IntegrationTests.Api;

/// <summary>
/// <c>GET /api/v1/notifications</c> and <c>/{id}</c> on the real host and a real database (NOTIFICATION_API_CONTRACT.md
/// section 3): the authorization matrix, ownership, paging, the shape of the view and what never leaves the service.
/// </summary>
public sealed class NotificationHistoryApiTests(PublicApiFixture fixture) : IClassFixture<PublicApiFixture>
{
    private const string List = "/api/v1/notifications";

    private string TokenOf(TokenSpec spec) => fixture.Tokens.CreateToken(spec);

    [Fact]
    public async Task OnlyAStorefrontUserToken_ReadsTheHistory()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var subject = PublicApiFixture.NewSubject();
        var id = Guid.CreateVersion7();

        var unauthorized = new (string Name, string? Token)[]
        {
            ("no token", null),
            ("garbage", "not-a-token"),
            ("a merchant token", fixture.MerchantToken(subject)),
            ("a service token of Notification's audience", fixture.Tokens.CreateToken(new TokenSpec { Audiences = ["notification-api"], Scope = "svc.notification.security-email" })),
            ("another audience", TokenOf(TokenSpec.Customer(subject) with { Audiences = ["ec-other"] })),
            ("an unknown signing key", TokenOf(TokenSpec.Customer(subject) with { SignWithUnknownKey = true })),
            ("expired", TokenOf(TokenSpec.Customer(subject) with { ExpiresIn = TimeSpan.FromMinutes(-10) })),
            ("not at+jwt", TokenOf(TokenSpec.Customer(subject) with { TokenType = "JWT" })),
        };
        var forbidden = new (string Name, string Token)[]
        {
            ("a service principal with the storefront audience", TokenOf(new TokenSpec { Audiences = ["ec-storefront"], Scope = "openid" })),
            ("a svc- client with a user principal", TokenOf(TokenSpec.Customer(subject) with { ClientId = "svc-order" })),
            ("a token without a principal type", TokenOf(TokenSpec.Customer(subject) with { PrincipalType = null })),
        };

        foreach (var url in new[] { List, $"{List}/{id}" })
        {
            foreach (var (name, token) in unauthorized)
            {
                using var response = await PublicApiFixture.GetAsync(client, url, token);
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{name} on {url}: expected 401, got {(int)response.StatusCode}.");
                PublicApiFixture.AssertNoStore(response);
            }

            foreach (var (name, token) in forbidden)
            {
                using var response = await PublicApiFixture.GetAsync(client, url, token);
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{name} on {url}: expected 403, got {(int)response.StatusCode}.");
                PublicApiFixture.AssertNoStore(response);
            }
        }

        // Claims that a token might carry beyond the contract's are ignored.
        var extra = TokenSpec.Customer(subject) with { ExtraClaims = new Dictionary<string, object> { ["tenant_id"] = Guid.NewGuid().ToString(), ["role"] = "admin" } };
        using var ok = await PublicApiFixture.GetAsync(client, List, TokenOf(extra));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task ASubject_SeesOnlyItsOwnNotifications_AndAnotherSubjectsAreNotFound()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var now = await Seed.DatabaseNowAsync(fixture.Database);
        var (alice, bob) = (PublicApiFixture.NewSubject(), PublicApiFixture.NewSubject());
        var aliceNotification = await fixture.SeedAsync(alice, now);
        var bobNotification = await fixture.SeedAsync(bob, now);
        var security = Seed.Security(now);
        await Seed.InsertAsync(fixture.Database, security);

        using var own = await PublicApiFixture.GetAsync(client, $"{List}/{aliceNotification.Id}", fixture.CustomerToken(alice));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(aliceNotification.Id, (await PublicApiFixture.JsonAsync(own)).GetProperty("id").GetGuid());

        // Another subject's notification, an unknown one, a security email and a malformed ID: one and the same answer.
        var absent = new[] { bobNotification.Id.ToString(), Guid.CreateVersion7().ToString(), security.Id.ToString(), "not-a-guid", Guid.Empty.ToString() };
        var answers = new List<(string Type, string Title, int Status, string Body)>();
        foreach (var id in absent)
        {
            using var response = await PublicApiFixture.GetAsync(client, $"{List}/{id}", fixture.CustomerToken(alice));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            PublicApiFixture.AssertNoStore(response);
            var problem = await PublicApiFixture.JsonAsync(response);
            Assert.EndsWith("/notification/notification-not-found", problem.GetProperty("type").GetString());
            answers.Add((problem.GetProperty("type").GetString()!, problem.GetProperty("title").GetString()!, problem.GetProperty("status").GetInt32(), id));
        }

        Assert.Single(answers.Select(a => (a.Type, a.Title, a.Status)).Distinct());

        using var list = await PublicApiFixture.GetAsync(client, List, fixture.CustomerToken(alice));
        var page = await PublicApiFixture.JsonAsync(list);
        Assert.Equal([aliceNotification.Id], page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(1, page.GetProperty("totalCount").GetInt32());

        // A subject with nothing has an empty history, not an error.
        using var empty = await PublicApiFixture.GetAsync(client, List, fixture.CustomerToken(PublicApiFixture.NewSubject()));
        var emptyPage = await PublicApiFixture.JsonAsync(empty);
        Assert.Equal((0, 0), (emptyPage.GetProperty("items").GetArrayLength(), emptyPage.GetProperty("totalCount").GetInt32()));
    }

    [Fact]
    public async Task TheHistory_IsNewestFirst_AndPagedWithinTheBounds()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var now = await Seed.DatabaseNowAsync(fixture.Database);
        var subject = PublicApiFixture.NewSubject();
        var mine = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            mine.Add((await fixture.SeedAsync(subject, now.AddMinutes(-i))).Id);
        }

        var token = fixture.CustomerToken(subject);

        using var first = await PublicApiFixture.GetAsync(client, $"{List}?page=1&pageSize=2", token);
        using var last = await PublicApiFixture.GetAsync(client, $"{List}?page=3&pageSize=2", token);
        using var beyond = await PublicApiFixture.GetAsync(client, $"{List}?page=4&pageSize=2", token);
        using var defaults = await PublicApiFixture.GetAsync(client, List, token);
        var (firstPage, lastPage, beyondPage, defaultPage) = (
            await PublicApiFixture.JsonAsync(first),
            await PublicApiFixture.JsonAsync(last),
            await PublicApiFixture.JsonAsync(beyond),
            await PublicApiFixture.JsonAsync(defaults));

        Assert.Equal(mine.Take(2), firstPage.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal((1, 2, 5), (firstPage.GetProperty("page").GetInt32(), firstPage.GetProperty("pageSize").GetInt32(), firstPage.GetProperty("totalCount").GetInt32()));
        Assert.Equal([mine[4]], lastPage.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(0, beyondPage.GetProperty("items").GetArrayLength());
        Assert.Equal(5, beyondPage.GetProperty("totalCount").GetInt32());
        Assert.Equal(mine, defaultPage.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal((1, 20), (defaultPage.GetProperty("page").GetInt32(), defaultPage.GetProperty("pageSize").GetInt32()));

        using var max = await PublicApiFixture.GetAsync(client, $"{List}?pageSize=100", token);
        Assert.Equal(HttpStatusCode.OK, max.StatusCode);

        foreach (var query in new[] { "page=0", "page=-1", "pageSize=0", "pageSize=101", "pageSize=-5", "page=abc", "pageSize=1.5", "page=99999999999", "page=2147483647" })
        {
            using var response = await PublicApiFixture.GetAsync(client, $"{List}?{query}", token);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{query}: expected 400, got {(int)response.StatusCode}.");
            PublicApiFixture.AssertNoStore(response);
        }

        using var invalid = await PublicApiFixture.GetAsync(client, $"{List}?pageSize=500", token);
        var problem = await PublicApiFixture.JsonAsync(invalid);
        Assert.EndsWith("/notification/validation-failed", problem.GetProperty("type").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty("pageSize", out _));
    }

    [Fact]
    public async Task TheView_ShowsOnlyWhatTheContractAllows()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var now = await Seed.DatabaseNowAsync(fixture.Database);
        var subject = PublicApiFixture.NewSubject();
        var pending = await fixture.SeedAsync(subject, now.AddMinutes(-1));
        var sent = await fixture.SeedAsync(subject, now);
        await fixture.Database.ExecuteAsync(
            "UPDATE Notifications SET Status = 'Sent', SentAt = @at, LeaseOwner = NULL, LeaseUntil = NULL, ProviderMessageId = 'provider-secret-id', LastErrorCode = 'some-error' WHERE Id = @id",
            ("@at", now.AddSeconds(4)),
            ("@id", sent.Id));

        using var response = await PublicApiFixture.GetAsync(client, $"{List}/{sent.Id}", fixture.CustomerToken(subject));
        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var view = JsonDocument.Parse(raw).RootElement;

        Assert.Equal(["createdAt", "id", "kind", "reference", "sentAt", "status"], view.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(("order-confirmed", "Sent", Seed.OrderNumber), (view.GetProperty("kind").GetString(), view.GetProperty("status").GetString(), view.GetProperty("reference").GetString()));
        Assert.NotEqual(JsonValueKind.Null, view.GetProperty("sentAt").ValueKind);
        Assert.DoesNotContain("provider-secret-id", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("some-error", raw, StringComparison.Ordinal);

        using var list = await PublicApiFixture.GetAsync(client, List, fixture.CustomerToken(subject));
        var items = (await PublicApiFixture.JsonAsync(list)).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([sent.Id, pending.Id], items.Select(i => i.GetProperty("id").GetGuid()));
        Assert.All(items, item => Assert.Equal(6, item.EnumerateObject().Count()));

        using var processing = await PublicApiFixture.GetAsync(client, $"{List}/{pending.Id}", fixture.CustomerToken(subject));
        var notYet = await PublicApiFixture.JsonAsync(processing);
        Assert.Equal(JsonValueKind.Null, notYet.GetProperty("sentAt").ValueKind);
    }

    [Fact]
    public async Task EveryAnswer_IsNotCached_AndCarriesTheCorrelationId()
    {
        fixture.RequireAvailable();
        using var client = fixture.Api.CreateClient();
        var token = fixture.CustomerToken(PublicApiFixture.NewSubject());

        var answers = new List<HttpResponseMessage>
        {
            await PublicApiFixture.GetAsync(client, List, token, "corr-history-1"),
            await PublicApiFixture.GetAsync(client, $"{List}/{Guid.CreateVersion7()}", token, "corr-history-2"),
            await PublicApiFixture.GetAsync(client, $"{List}?page=0", token, "corr-history-3"),
            await PublicApiFixture.GetAsync(client, List, null, "corr-history-4"),
            await PublicApiFixture.GetAsync(client, List, fixture.MerchantToken("someone"), "corr-history-5"),
        };

        try
        {
            for (var i = 0; i < answers.Count; i++)
            {
                PublicApiFixture.AssertNoStore(answers[i]);
                Assert.Equal($"corr-history-{i + 1}", Assert.Single(answers[i].Headers.GetValues("X-Correlation-ID")));
            }

            foreach (var problem in new[] { answers[1], answers[2] })
            {
                var json = await PublicApiFixture.JsonAsync(problem);
                Assert.True(json.TryGetProperty("traceId", out _));
                Assert.StartsWith("corr-history-", json.GetProperty("correlationId").GetString());
                Assert.StartsWith("GET /api/v1/notifications", json.GetProperty("instance").GetString());
            }
        }
        finally
        {
            answers.ForEach(a => a.Dispose());
        }
    }
}

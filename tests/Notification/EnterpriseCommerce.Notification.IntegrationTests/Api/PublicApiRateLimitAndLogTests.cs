using System.Diagnostics.Metrics;
using System.Net;
using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Notification.IntegrationTests.Api;

/// <summary>The per-subject limiter of the public routes (NOTIFICATION_API_CONTRACT.md section 2.2) and what the host logs about them.</summary>
public sealed class PublicApiRateLimitAndLogTests(PublicApiFixture fixture) : IClassFixture<PublicApiFixture>
{
    private const string List = "/api/v1/notifications";
    private const string Prefs = "/api/v1/notifications/preferences";

    [Fact]
    public async Task APublicRoute_AnswersTooManyRequests_PerSubject()
    {
        fixture.RequireAvailable();
        using var client = fixture.Limited.CreateClient();
        var (alice, bob) = (PublicApiFixture.NewSubject(), PublicApiFixture.NewSubject());
        var aliceToken = fixture.CustomerToken(alice);

        // The window is shared by the history and the preferences: one allowance per subject.
        for (var i = 0; i < PublicApiFixture.LimitedPermits; i++)
        {
            using var allowed = await PublicApiFixture.GetAsync(client, i % 2 == 0 ? List : Prefs, aliceToken);
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }

        using var limited = await PublicApiFixture.SendAsync(client, HttpMethod.Get, List, aliceToken, correlationId: "corr-limit-1");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var retryAfter = Assert.Single(limited.Headers.GetValues("Retry-After"));
        Assert.True(int.TryParse(retryAfter, out var seconds) && seconds is >= 1 and <= 60, $"Retry-After was '{retryAfter}'.");
        PublicApiFixture.AssertNoStore(limited);
        var problem = await PublicApiFixture.JsonAsync(limited);
        Assert.EndsWith("/notification/rate-limited", problem.GetProperty("type").GetString());
        Assert.Equal(429, problem.GetProperty("status").GetInt32());
        Assert.Equal("corr-limit-1", problem.GetProperty("correlationId").GetString());

        // A write is limited too, before it reaches the database.
        using var write = await PublicApiFixture.PutAsync(client, "MerchantOrderActivity", aliceToken, "{\"enabled\":false}", "\"0\"");
        Assert.Equal(HttpStatusCode.TooManyRequests, write.StatusCode);
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM PreferenceChanges WHERE Subject = @s", ("@s", alice)));

        // Another subject has its own allowance, and the first one's merchant token shares the first one's window.
        using var other = await PublicApiFixture.GetAsync(client, List, fixture.CustomerToken(bob));
        using var sameSubject = await PublicApiFixture.GetAsync(client, Prefs, fixture.MerchantToken(alice));
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, sameSubject.StatusCode);
    }

    [Fact]
    public async Task Refusals_DoNotUseUpTheSubjectsAllowance_AndAreNotLimited()
    {
        fixture.RequireAvailable();
        using var client = fixture.Limited.CreateClient();
        var subject = PublicApiFixture.NewSubject();

        for (var i = 0; i < PublicApiFixture.LimitedPermits * 2; i++)
        {
            using var refused = await PublicApiFixture.GetAsync(client, List, null);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        using var response = await PublicApiFixture.GetAsync(client, List, fixture.CustomerToken(subject));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TheLimiter_IsCountedWithoutALabel()
    {
        fixture.RequireAvailable();
        long count = 0;
        var tagged = false;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == NotificationMetrics.MeterName && instrument.Name == "notification.api.rate_limited")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            Interlocked.Add(ref count, value);
            tagged |= tags.Length > 0;
        });
        listener.Start();
        using var client = fixture.Limited.CreateClient();
        var token = fixture.CustomerToken(PublicApiFixture.NewSubject());

        for (var i = 0; i < PublicApiFixture.LimitedPermits + 2; i++)
        {
            (await PublicApiFixture.GetAsync(client, List, token)).Dispose();
        }

        Assert.True(Interlocked.Read(ref count) >= 2);
        Assert.False(tagged);
    }

    [Fact]
    public async Task NothingLogsASubject_NotEvenOnRefusalsAndFailures()
    {
        fixture.RequireAvailable();
        using var client = fixture.Limited.CreateClient();
        var subject = $"subject-secret-{Guid.NewGuid():N}";
        var token = fixture.CustomerToken(subject);
        var merchant = fixture.MerchantToken(subject);

        (await PublicApiFixture.GetAsync(client, Prefs, token)).Dispose();
        (await PublicApiFixture.PutAsync(client, "MerchantOrderActivity", token, "{\"enabled\":false}", "\"0\"")).Dispose();
        (await PublicApiFixture.PutAsync(client, "MerchantOrderActivity", token, "{\"enabled\":false}", "\"0\"")).Dispose();
        (await PublicApiFixture.PutAsync(client, "Security", token, "{\"enabled\":false}", null)).Dispose();
        (await PublicApiFixture.PutAsync(client, "Nope", token, "nonsense", null)).Dispose();
        (await PublicApiFixture.GetAsync(client, $"{List}/{Guid.CreateVersion7()}", token)).Dispose();
        (await PublicApiFixture.GetAsync(client, $"{List}?page=0", token)).Dispose();
        (await PublicApiFixture.GetAsync(client, List, merchant)).Dispose();
        (await PublicApiFixture.GetAsync(client, List, "not-a-token")).Dispose();
        for (var i = 0; i < PublicApiFixture.LimitedPermits; i++)
        {
            (await PublicApiFixture.GetAsync(client, List, token)).Dispose();
        }

        var text = fixture.Logs.AllText().ToList();
        Assert.NotEmpty(text);
        Assert.DoesNotContain(text, t => t.Contains(subject, StringComparison.Ordinal));
        Assert.DoesNotContain(text, t => t.Contains(token, StringComparison.Ordinal));
    }
}

using System.Net;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Notification.IntegrationTests.Api;

/// <summary>Health, readiness, the configuration that must refuse to start, and the fail-closed fallback (ADR-040 section 11).</summary>
public sealed class HostTests(NotificationApiFixture fixture) : IClassFixture<NotificationApiFixture>
{
    [Fact]
    public async Task Readiness_AnswersOk_WhenTheMigratedDatabaseIsReachable()
    {
        fixture.RequireAvailable();

        using var client = fixture.Factory.CreateClient();
        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("/health")]
    [InlineData("/health/live")]
    public async Task Liveness_AnswersOk_EvenWithoutADatabase(string path)
    {
        await using var factory = fixture.CreateFactory(NotificationApiFixture.UnreachableConnection);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Readiness_AnswersUnavailable_WhenTheDatabaseIsUnreachable()
    {
        await using var factory = fixture.CreateFactory(NotificationApiFixture.UnreachableConnection);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Unhealthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Readiness_AnswersUnavailable_UntilTheMigrationsAreApplied()
    {
        // The database does not exist yet: not ready. The Development-only startup step then creates it.
        fixture.RequireAvailable();
        var empty = new UnmigratedSqlServerTestDatabase();
        await empty.InitializeAsync();
        try
        {
            await using var factory = fixture.CreateFactory(empty.ConnectionString);
            using var client = factory.CreateClient();

            using var before = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, before.StatusCode);

            await using var migrating = fixture.CreateFactory(empty.ConnectionString, builder =>
                builder.UseSetting("Notification:Database:ApplyMigrationsAtStartup", "true"));
            using var migratingClient = migrating.CreateClient();
            using var after = await migratingClient.GetAsync("/health/ready", TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        }
        finally
        {
            await empty.DisposeAsync();
        }
    }

    [Fact]
    public void AMissingConnectionString_RefusesToStart()
    {
        // ValidateOnStart: a host without ConnectionStrings:NotificationDatabase never serves a request.
        using var factory = fixture.CreateFactory(configure: builder => builder.UseSetting("ConnectionStrings:NotificationDatabase", string.Empty));

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("NotificationDatabase", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingIssuer_RefusesToStart()
    {
        using var factory = fixture.CreateFactory(configure: builder => builder.UseSetting("Notification:Authentication:Issuer", string.Empty));

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Notification:Authentication:Issuer", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAnonymousRequestToAnyPathButHealth_IsRefusedAndStillCarriesTheCorrelationId()
    {
        // The fallback policy denies everything that states no policy, unmatched paths included: an anonymous caller
        // learns nothing about the service's routes, and the correlation ID is still echoed.
        await using var factory = fixture.CreateFactory(NotificationApiFixture.UnreachableConnection);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/notifications");
        request.Headers.Add("X-Correlation-ID", "test-correlation-1");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("test-correlation-1", Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
    }

    [Theory]
    [InlineData("customer")]
    [InlineData("merchant")]
    public async Task AValidUserTokenToAnUnknownEndpoint_IsStillDeniedByTheFallbackPolicy(string kind)
    {
        // The route does not exist, so no policy names it: the fallback policy denies by default, whatever the token.
        await using var factory = fixture.CreateFactory(NotificationApiFixture.UnreachableConnection);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/unknown-resource");
        request.Headers.Authorization = new("Bearer", kind == "customer" ? fixture.CustomerToken("subject-1") : fixture.MerchantToken("subject-1"));

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"Unexpected {(int)response.StatusCode}.");
    }
}

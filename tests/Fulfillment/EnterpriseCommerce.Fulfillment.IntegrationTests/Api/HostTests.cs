using System.Net;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Api;

/// <summary>Health, readiness and the Development-only migration at startup (ADR-037 section 10).</summary>
public sealed class HostTests(FulfillmentApiFixture fixture) : IClassFixture<FulfillmentApiFixture>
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
        await using var factory = fixture.CreateFactory(FulfillmentApiFixture.UnreachableConnection);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Readiness_AnswersUnavailable_WhenTheDatabaseIsUnreachable()
    {
        await using var factory = fixture.CreateFactory(FulfillmentApiFixture.UnreachableConnection);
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

            // The Development-only startup step creates the database and applies every migration.
            await using var migrating = fixture.CreateFactory(empty.ConnectionString, builder =>
                builder.UseSetting("Fulfillment:Database:ApplyMigrationsAtStartup", "true"));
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
    public async Task AnAnonymousRequestToAnyPathButHealth_IsRefusedAndStillCarriesTheCorrelationId()
    {
        // The fallback policy denies everything that states no policy, unmatched paths included: an anonymous caller
        // learns nothing about the service's routes, and the correlation ID is still echoed.
        await using var factory = fixture.CreateFactory(FulfillmentApiFixture.UnreachableConnection);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/fulfillment/nothing");
        request.Headers.Add("X-Correlation-ID", "test-correlation-1");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("test-correlation-1", Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
    }
}

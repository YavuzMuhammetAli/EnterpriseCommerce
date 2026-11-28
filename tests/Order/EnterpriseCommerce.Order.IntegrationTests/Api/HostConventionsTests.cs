using System.Net;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace EnterpriseCommerce.Order.IntegrationTests.Api;

/// <summary>The host conventions (ORDER_OPERATIONS.md section 3, ORDER_API_CONTRACT.md section 1).</summary>
public sealed class HostConventionsTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    [Fact]
    public async Task Liveness_NeedsNoDependency()
    {
        await using var factory = WithoutDatabase();
        using var client = factory.CreateClient();

        foreach (var path in new[] { "/health", "/health/live" })
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task Readiness_FollowsTheDatabase()
    {
        fixture.RequireAvailable();
        using (var client = fixture.CreateClient())
        {
            using var ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        }

        await using var withoutDatabase = WithoutDatabase();
        using var unreachable = await withoutDatabase.CreateClient().GetAsync("/health/ready", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unreachable.StatusCode);
        Assert.Equal("Unhealthy", await unreachable.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheCorrelationId_IsEchoed_OrReplacedWhenUnsafe()
    {
        using var client = fixture.CreateClient();
        using var echoed = new HttpRequestMessage(HttpMethod.Get, "/health");
        echoed.Headers.TryAddWithoutValidation("X-Correlation-ID", "corr-order-1");
        using var unsafeId = new HttpRequestMessage(HttpMethod.Get, "/health");
        unsafeId.Headers.TryAddWithoutValidation("X-Correlation-ID", "bad id\r\n");

        using var first = await client.SendAsync(echoed, TestContext.Current.CancellationToken);
        using var second = await client.SendAsync(unsafeId, TestContext.Current.CancellationToken);

        Assert.Equal("corr-order-1", Assert.Single(first.Headers.GetValues("X-Correlation-ID")));
        Assert.True(Guid.TryParse(Assert.Single(second.Headers.GetValues("X-Correlation-ID")), out _));
    }

    [Fact]
    public async Task AnUnknownPath_IsNotServedAnonymously()
    {
        using var client = fixture.CreateClient();

        using var internalPath = await client.GetAsync("/internal/v1/orders", TestContext.Current.CancellationToken);

        Assert.True(internalPath.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized, internalPath.StatusCode.ToString());
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> WithoutDatabase() =>
        fixture.CreateFactory(builder => builder.UseSetting("ConnectionStrings:OrderDatabase", OrderApiFixture.UnreachableDatabase));
}

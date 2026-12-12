using System.Net;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Notification.IntegrationTests.Api;

/// <summary><c>/health/delivery</c> on the real host: Degraded, never Unhealthy, and never part of readiness (ADR-040 section 11).</summary>
public sealed class DeliveryHealthTests : IAsyncLifetime
{
    // One instance per test: every test has its own throwaway database, so none depends on the rows another one left.
    private readonly NotificationApiFixture fixture = new();

    public ValueTask InitializeAsync() => fixture.InitializeAsync();

    public ValueTask DisposeAsync() => fixture.DisposeAsync();

    private static async Task<string> BodyAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<string> EventuallyAsync(HttpClient client, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        string body;
        while ((body = await BodyAsync(client, "/health/delivery")) != expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        return body;
    }

    [Fact]
    public async Task AWorkerThatCycles_OnAHealthyDatabase_IsHealthy()
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateFactory(configure: builder => builder.UseSetting("Notification:Delivery:BacklogInterval", "00:00:01"));
        using var client = factory.CreateClient();

        Assert.Equal("Healthy", await EventuallyAsync(client, "Healthy"));
        Assert.Equal("Healthy", await BodyAsync(client, "/health/ready"));
    }

    [Fact]
    public async Task ADisabledWorker_IsDegraded_AndTheServiceStaysReady()
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateFactory(configure: builder => builder.UseSetting("Notification:Delivery:Enabled", "false"));
        using var client = factory.CreateClient();

        Assert.Equal("Degraded", await BodyAsync(client, "/health/delivery"));
        Assert.Equal("Healthy", await BodyAsync(client, "/health/ready"));
    }

    [Fact]
    public async Task AnUnreachableDatabase_IsDegraded_NotUnhealthy_ForDelivery()
    {
        await using var factory = fixture.CreateFactory(NotificationApiFixture.UnreachableConnection);
        using var client = factory.CreateClient();

        Assert.Equal("Degraded", await BodyAsync(client, "/health/delivery"));
    }

    [Fact]
    public async Task ANotificationThatNeedsAnOperator_MakesDeliveryDegraded()
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateFactory(configure: builder => builder.UseSetting("Notification:Delivery:BacklogInterval", "00:00:01"));
        using var client = factory.CreateClient();
        Assert.Equal("Healthy", await EventuallyAsync(client, "Healthy"));

        var now = await Seed.DatabaseNowAsync(fixture.Database);
        var notification = Seed.Customer(now.AddMinutes(-10));
        notification.Claim("w", now.AddMinutes(1), now.AddMinutes(-10), Seed.Policy, Seed.NoJitter);
        notification.RequireIntervention("w", "template-error", now.AddMinutes(-9));
        await Seed.InsertAsync(fixture.Database, notification);

        // The next backlog observation sees it.
        Assert.Equal("Degraded", await EventuallyAsync(client, "Degraded"));
        Assert.Equal("Healthy", await BodyAsync(client, "/health/ready"));
    }

    [Fact]
    public async Task AnInvalidDeliverySetting_RefusesToStart()
    {
        fixture.RequireAvailable();
        using var factory = fixture.CreateFactory(configure: builder => builder.UseSetting("Notification:Delivery:BatchSize", "0"));

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Notification:Delivery", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExpiredNotificationThatNeededAnOperator_IsClosedByTheSweep_AndDeliveryIsHealthyAgain()
    {
        fixture.RequireAvailable();
        var now = await Seed.DatabaseNowAsync(fixture.Database);
        var notification = Seed.Security(now.AddMinutes(-10));
        notification.Claim("w", now.AddMinutes(1), now.AddMinutes(-10), Seed.Policy, Seed.NoJitter);
        notification.RequireIntervention("w", "template-error", now.AddMinutes(-9));
        await Seed.InsertAsync(fixture.Database, notification);
        await Seed.InsertContentAsync(fixture.Database, notification);
        await fixture.Database.ExecuteAsync(
            "UPDATE Notifications SET ExpiresAt = DATEADD(second, -30, SYSDATETIMEOFFSET()) WHERE Id = @id", ("@id", notification.Id));

        await using var factory = fixture.CreateFactory(configure: builder => builder.UseSetting("Notification:Delivery:BacklogInterval", "00:00:01"));
        using var client = factory.CreateClient();

        // The first observation sees the intervention, the sweep of the same cycle closes it, the next observation is clean.
        Assert.Equal("Healthy", await EventuallyAsync(client, "Healthy"));
        var row = await Rows.NotificationAsync(fixture.Database, notification.Id);
        Assert.Equal((NotificationStatus.Failed, "intervention-expired"), (row.Status, row.LastErrorCode));
        Assert.False(await Rows.HasContentAsync(fixture.Database, notification.Id));
    }
}

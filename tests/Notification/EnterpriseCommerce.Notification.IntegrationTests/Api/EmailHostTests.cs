using System.Net;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Notification.IntegrationTests.Api;

/// <summary>The email configuration on the real host (ADR-041 sections 6 and 7): invalid settings refuse the start, valid ones are ready.</summary>
public sealed class EmailHostTests : IAsyncLifetime
{
    private readonly NotificationApiFixture fixture = new();

    public ValueTask InitializeAsync() => fixture.InitializeAsync();

    public ValueTask DisposeAsync() => fixture.DisposeAsync();

    [Theory]
    [InlineData("DevelopmentSink", "smtp.example.com", "None")]
    [InlineData("DevelopmentSink", "10.0.0.5", "None")]
    [InlineData("DevelopmentSink", "localhost", "StartTls")]
    [InlineData("Smtp", "smtp.example.com", "None")]
    [InlineData("Carrier-pigeon", "localhost", "None")]
    public void InvalidEmailSettings_RefuseToStart(string provider, string host, string security)
    {
        using var factory = fixture.CreateFactory(configure: builder =>
        {
            builder.UseSetting("Notification:Email:Provider", provider);
            builder.UseSetting("Notification:Email:Host", host);
            builder.UseSetting("Notification:Email:Port", "1025");
            builder.UseSetting("Notification:Email:Security", security);
            builder.UseSetting("Notification:Email:FromAddress", "notifications@example.test");
        });

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Notification:Email", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDevelopmentSink_OnALocalHost_StartsAndIsLive()
    {
        await using var factory = fixture.CreateFactory(configure: builder =>
        {
            builder.UseSetting("Notification:Email:Provider", "DevelopmentSink");
            builder.UseSetting("Notification:Email:Host", "localhost");
            builder.UseSetting("Notification:Email:Port", "1025");
            builder.UseSetting("Notification:Email:Security", "None");
            builder.UseSetting("Notification:Email:FromAddress", "notifications@example.test");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ADevelopmentHostWithNoProvider_StartsAndStaysReady_BecauseReadinessIsConfigurationValidity()
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}

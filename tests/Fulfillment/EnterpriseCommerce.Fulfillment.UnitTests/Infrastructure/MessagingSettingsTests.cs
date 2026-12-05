using EnterpriseCommerce.Fulfillment.Infrastructure.Processing;
using EnterpriseCommerce.Fulfillment.Infrastructure.ServiceClients;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Infrastructure;

/// <summary>The intake worker's and the service client's settings refuse values that would run the service unsafely.</summary>
public sealed class MessagingSettingsTests
{
    [Fact]
    public void TheIntakeWorkerDefaults_AreValid_AndEnabled()
    {
        var options = new IntakeWorkerOptions();

        Assert.True(options.Enabled);
        Assert.Empty(options.Validate());
    }

    [Theory]
    [InlineData("PollInterval", "00:00:00.010")]
    [InlineData("PollInterval", "00:02:00")]
    [InlineData("BatchSize", "0")]
    [InlineData("BatchSize", "201")]
    [InlineData("LeaseDuration", "00:00:05")]
    [InlineData("LeaseDuration", "00:11:00")]
    [InlineData("MaxParallelism", "0")]
    [InlineData("MaxParallelism", "33")]
    [InlineData("StaleAfter", "00:00:30")]
    [InlineData("StaleAfter", "8.00:00:00")]
    [InlineData("BacklogInterval", "00:00:00")]
    public void AnOutOfRangeIntakeSetting_IsNamedAndRefused(string name, string value)
    {
        var options = new IntakeWorkerOptions();
        switch (name)
        {
            case "PollInterval": options.PollInterval = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "BatchSize": options.BatchSize = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "LeaseDuration": options.LeaseDuration = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "MaxParallelism": options.MaxParallelism = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            case "StaleAfter": options.StaleAfter = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
            default: options.BacklogInterval = TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
        }

        Assert.Contains(options.Validate(), problem => problem.Contains(name, StringComparison.Ordinal));
    }

    [Fact]
    public void TheServiceClient_IsOptionalInDevelopment_AndRequiredOutsideIt()
    {
        var options = new ServiceClientOptions();

        Assert.Empty(options.Validate(isDevelopment: true));
        Assert.NotEmpty(options.Validate(isDevelopment: false));
        Assert.Equal("svc-fulfillment", options.ClientId);
    }

    [Fact]
    public void APartialServiceClient_IsAnError_NotADisabledClient()
    {
        var options = new ServiceClientOptions { PrivateKeyPath = "/keys/svc-fulfillment.pem" };

        Assert.True(options.IsSpecified);
        Assert.Contains(options.Validate(isDevelopment: true), problem => problem.Contains("TokenEndpoint", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("bff-storefront")]
    [InlineData("svc-")]
    public void TheServiceClientMustBeASvcClient(string clientId)
    {
        var options = new ServiceClientOptions
        {
            TokenEndpoint = new Uri("https://identity.example/connect/token"),
            Issuer = new Uri("https://identity.example/"),
            PrivateKeyPath = "/keys/k.pem",
            ClientId = clientId,
        };

        Assert.Contains(options.Validate(isDevelopment: false), problem => problem.Contains("svc-", StringComparison.Ordinal));
    }

    [Fact]
    public void TheOrderSnapshotAddress_IsRequiredOutsideDevelopment_NeedsTheServiceClient_AndHttps()
    {
        var unset = new OrderSnapshotOptions();
        var http = new OrderSnapshotOptions { BaseAddress = new Uri("http://order.internal/") };
        var noSlash = new OrderSnapshotOptions { BaseAddress = new Uri("https://order.internal/api") };
        var good = new OrderSnapshotOptions { BaseAddress = new Uri("https://order.internal/") };

        Assert.Empty(unset.Validate(isDevelopment: true, serviceClientSpecified: false));
        Assert.NotEmpty(unset.Validate(isDevelopment: false, serviceClientSpecified: true));
        Assert.NotEmpty(http.Validate(isDevelopment: false, serviceClientSpecified: true));
        Assert.Empty(http.Validate(isDevelopment: true, serviceClientSpecified: true));
        Assert.NotEmpty(noSlash.Validate(isDevelopment: true, serviceClientSpecified: true));
        Assert.NotEmpty(good.Validate(isDevelopment: false, serviceClientSpecified: false));
        Assert.Empty(good.Validate(isDevelopment: false, serviceClientSpecified: true));
        Assert.Equal("svc.order.fulfillment-snapshots", OrderSnapshotOptions.Scope);
    }
}

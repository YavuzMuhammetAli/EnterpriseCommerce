using EnterpriseCommerce.Order.Api.Security;

namespace EnterpriseCommerce.Order.UnitTests.Application;

/// <summary>The token validation settings refuse a host that could not validate storefront tokens safely.</summary>
public sealed class SecuritySettingsTests
{
    [Fact]
    public void TheStorefrontAudience_IsTheDefault()
    {
        var settings = new OrderAuthenticationSettings { Issuer = "https://identity.example/" };

        Assert.Equal(["ec-storefront"], settings.EffectiveUserAudiences);
        Assert.Empty(settings.Validate(isDevelopment: false));
    }

    [Theory]
    [InlineData(null, false, "Issuer must be an absolute URI")]
    [InlineData("not a uri", true, "Issuer must be an absolute URI")]
    [InlineData("http://identity.example/", false, "Issuer must use HTTPS outside Development")]
    public void AnUnusableIssuer_IsRefused(string? issuer, bool isDevelopment, string expected)
    {
        var settings = new OrderAuthenticationSettings { Issuer = issuer };

        Assert.Contains(settings.Validate(isDevelopment), problem => problem.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void AnHttpIssuer_IsAllowedInDevelopmentOnly()
    {
        var settings = new OrderAuthenticationSettings { Issuer = "http://localhost:7101/" };

        Assert.Empty(settings.Validate(isDevelopment: true));
        Assert.NotEmpty(settings.Validate(isDevelopment: false));
    }

    [Fact]
    public void AnEmptyAudience_OrARelativeMetadataAddress_IsRefused()
    {
        var settings = new OrderAuthenticationSettings
        {
            Issuer = "https://identity.example/",
            MetadataAddress = "relative/path",
            UserAudiences = ["ec-storefront", " "],
        };

        var problems = settings.Validate(isDevelopment: false).ToList();

        Assert.Contains(problems, problem => problem.Contains("MetadataAddress", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.Contains("UserAudiences", StringComparison.Ordinal));
    }

    [Fact]
    public void TheServiceAudience_IsOrderApi_AndCannotBeAUserAudience()
    {
        var defaults = new OrderAuthenticationSettings { Issuer = "https://identity.example/" };
        var clash = new OrderAuthenticationSettings { Issuer = "https://identity.example/", UserAudiences = ["order-api"] };
        var empty = new OrderAuthenticationSettings { Issuer = "https://identity.example/", ServiceAudience = " " };

        Assert.Equal("order-api", defaults.ServiceAudience);
        Assert.Empty(defaults.Validate(isDevelopment: false));
        Assert.NotEmpty(clash.Validate(isDevelopment: false));
        Assert.Contains(empty.Validate(isDevelopment: false), problem => problem.Contains("ServiceAudience", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFulfillmentSnapshotAllowList_IsEmptyByDefault_AndAcceptsOnlySvcClients()
    {
        Assert.Empty(new FulfillmentSnapshotSettings().AllowedClientIds);
        Assert.Empty(new FulfillmentSnapshotSettings().Validate());
        Assert.Empty(new FulfillmentSnapshotSettings { AllowedClientIds = ["svc-fulfillment"] }.Validate());
        Assert.Equal("svc.order.fulfillment-snapshots", FulfillmentSnapshotSettings.Scope);

        foreach (var entry in new[] { "svc-", "bff-storefront", "", "SVC-fulfillment" })
        {
            Assert.NotEmpty(new FulfillmentSnapshotSettings { AllowedClientIds = [entry] }.Validate());
        }
    }

    [Fact]
    public void TheNotificationContextAllowList_IsEmptyByDefault_AndAcceptsOnlySvcClients()
    {
        Assert.Empty(new NotificationContextSettings().AllowedClientIds);
        Assert.Empty(new NotificationContextSettings().Validate());
        Assert.Empty(new NotificationContextSettings { AllowedClientIds = ["svc-notification"] }.Validate());
        Assert.Equal("svc.order.notification-context", NotificationContextSettings.Scope);

        foreach (var entry in new[] { "svc-", "bff-storefront", "", "SVC-notification" })
        {
            Assert.NotEmpty(new NotificationContextSettings { AllowedClientIds = [entry] }.Validate());
        }
    }
}

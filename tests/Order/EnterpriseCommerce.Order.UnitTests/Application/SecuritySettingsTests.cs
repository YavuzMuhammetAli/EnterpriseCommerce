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
}

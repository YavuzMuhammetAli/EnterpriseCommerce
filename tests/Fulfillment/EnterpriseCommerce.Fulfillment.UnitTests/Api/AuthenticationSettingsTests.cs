using EnterpriseCommerce.Fulfillment.Api.Security;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Api;

/// <summary>The token validation settings (ADR-037 section 7): two audience groups that must stay separate.</summary>
public sealed class AuthenticationSettingsTests
{
    [Fact]
    public void TheDefaults_AreTheMerchantPortalAndTheStorefront()
    {
        var settings = new FulfillmentAuthenticationSettings { Issuer = "https://identity.example/" };

        Assert.Empty(settings.Validate(isDevelopment: false));
        Assert.Equal(["ec-merchant"], settings.EffectiveMerchantAudiences);
        Assert.Equal(["ec-storefront"], settings.EffectiveCustomerAudiences);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not a uri")]
    [InlineData("/relative")]
    public void AMissingOrRelativeIssuer_IsRefused(string? issuer) =>
        Assert.NotEmpty(new FulfillmentAuthenticationSettings { Issuer = issuer }.Validate(isDevelopment: true));

    [Fact]
    public void AnHttpIssuer_IsRefusedOutsideDevelopmentOnly()
    {
        var settings = new FulfillmentAuthenticationSettings { Issuer = "http://localhost:7101/" };

        Assert.Empty(settings.Validate(isDevelopment: true));
        Assert.NotEmpty(settings.Validate(isDevelopment: false));
    }

    [Fact]
    public void AnAudienceInBothGroups_IsRefused()
    {
        var settings = new FulfillmentAuthenticationSettings
        {
            Issuer = "https://identity.example/",
            MerchantAudiences = ["ec-merchant", "ec-storefront"],
        };

        Assert.Contains("distinct", Assert.Single(settings.Validate(isDevelopment: false)));
    }

    [Fact]
    public void ABlankAudience_IsRefused()
    {
        var settings = new FulfillmentAuthenticationSettings { Issuer = "https://identity.example/", CustomerAudiences = [" "] };

        Assert.NotEmpty(settings.Validate(isDevelopment: false));
    }
}

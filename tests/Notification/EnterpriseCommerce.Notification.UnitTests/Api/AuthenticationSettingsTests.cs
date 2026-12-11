using EnterpriseCommerce.Notification.Api.Security;

namespace EnterpriseCommerce.Notification.UnitTests.Api;

/// <summary>The token validation settings (NOTIFICATION_API_CONTRACT.md section 2.1): three audience groups that must stay separate.</summary>
public sealed class AuthenticationSettingsTests
{
    [Fact]
    public void TheDefaults_AreTheStorefrontTheMerchantPortalAndTheServiceAudience()
    {
        var settings = new NotificationAuthenticationSettings { Issuer = "https://identity.example/" };

        Assert.Empty(settings.Validate(isDevelopment: false));
        Assert.Equal(["ec-storefront"], settings.EffectiveCustomerAudiences);
        Assert.Equal(["ec-merchant"], settings.EffectiveMerchantAudiences);
        Assert.Equal("notification-api", settings.EffectiveServiceAudience);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not a uri")]
    [InlineData("/relative")]
    public void AMissingOrRelativeIssuer_IsRefused(string? issuer) =>
        Assert.NotEmpty(new NotificationAuthenticationSettings { Issuer = issuer }.Validate(isDevelopment: true));

    [Fact]
    public void AnHttpIssuer_IsRefusedOutsideDevelopmentOnly()
    {
        var settings = new NotificationAuthenticationSettings { Issuer = "http://localhost:7101/" };

        Assert.Empty(settings.Validate(isDevelopment: true));
        Assert.NotEmpty(settings.Validate(isDevelopment: false));
    }

    [Fact]
    public void AnAudienceInBothUserGroups_IsRefused()
    {
        var settings = new NotificationAuthenticationSettings
        {
            Issuer = "https://identity.example/",
            MerchantAudiences = ["ec-merchant", "ec-storefront"],
        };

        Assert.Contains("distinct", Assert.Single(settings.Validate(isDevelopment: false)));
    }

    [Fact]
    public void AServiceAudienceSharedWithAUserAudience_IsRefused()
    {
        var settings = new NotificationAuthenticationSettings { Issuer = "https://identity.example/", ServiceAudience = "ec-storefront" };

        Assert.Contains("distinct", Assert.Single(settings.Validate(isDevelopment: false)));
    }

    [Fact]
    public void ABlankAudience_IsRefused()
    {
        var settings = new NotificationAuthenticationSettings { Issuer = "https://identity.example/", CustomerAudiences = [" "] };

        Assert.NotEmpty(settings.Validate(isDevelopment: false));
    }

    [Fact]
    public void AMalformedMetadataAddress_IsRefused()
    {
        var settings = new NotificationAuthenticationSettings { Issuer = "https://identity.example/", MetadataAddress = "nope" };

        Assert.NotEmpty(settings.Validate(isDevelopment: false));
    }
}

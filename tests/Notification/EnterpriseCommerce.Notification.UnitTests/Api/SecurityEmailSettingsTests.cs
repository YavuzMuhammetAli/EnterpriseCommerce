using EnterpriseCommerce.Notification.Api.Security;
using EnterpriseCommerce.Notification.Application.Intake;

namespace EnterpriseCommerce.Notification.UnitTests.Api;

/// <summary>The security-email intake's configuration rules (ADR-042 sections 1 and 2).</summary>
public sealed class SecurityEmailSettingsTests
{
    [Fact]
    public void TheCallerAllowList_IsEmptyByDefault_AndAcceptsOnlyServiceClients()
    {
        Assert.Empty(new SecurityEmailCallerSettings().AllowedClientIds);
        Assert.Empty(new SecurityEmailCallerSettings { AllowedClientIds = ["svc-identity"] }.Validate());
        Assert.All(new[] { "bff-merchant", "svc-", "", "Svc-identity" }, id =>
            Assert.NotEmpty(new SecurityEmailCallerSettings { AllowedClientIds = [id] }.Validate()));
    }

    [Fact]
    public void LinkOrigins_AreRequiredOutsideDevelopmentOnly()
    {
        var empty = new SecurityEmailIntakeSettings();

        Assert.Empty(empty.Validate(isDevelopment: true));
        Assert.Contains("required outside Development", Assert.Single(empty.Validate(isDevelopment: false)), StringComparison.Ordinal);
        Assert.Empty(new SecurityEmailIntakeSettings { AllowedLinkOrigins = ["https://accounts.example.test"] }.Validate(isDevelopment: false));
    }

    [Theory]
    [InlineData("http://accounts.example.test")]
    [InlineData("accounts.example.test")]
    [InlineData("https://accounts.example.test/account")]
    [InlineData("https://accounts.example.test/?x=1")]
    [InlineData("https://user:pw@accounts.example.test")]
    [InlineData("")]
    public void ALinkOrigin_ThatIsNotABareHttpsOrigin_IsRefused(string origin) =>
        Assert.NotEmpty(new SecurityEmailIntakeSettings { AllowedLinkOrigins = [origin] }.Validate(isDevelopment: true));

    [Theory]
    [InlineData("https://accounts.example.test")]
    [InlineData("https://accounts.example.test/")]
    [InlineData("https://localhost:7101")]
    public void ABareHttpsOrigin_IsAccepted(string origin) =>
        Assert.Empty(new SecurityEmailIntakeSettings { AllowedLinkOrigins = [origin] }.Validate(isDevelopment: true));

    [Fact]
    public void TheLandingPaths_MustBeRooted() =>
        Assert.NotEmpty(new SecurityEmailIntakeSettings { ConfirmationPath = "account/confirm-email" }.Validate(isDevelopment: true));
}

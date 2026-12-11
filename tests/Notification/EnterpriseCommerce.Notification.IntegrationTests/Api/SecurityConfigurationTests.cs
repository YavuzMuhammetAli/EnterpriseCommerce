using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.IntegrationTests.Api;

/// <summary>
/// The three-scheme design (NOTIFICATION_API_CONTRACT.md section 2.1): a wrong-audience token must fail
/// <i>authentication</i> (401), which needs one scheme per audience group. The behaviour tests with real tokens come with the
/// endpoints; this pins the wiring they rely on.
/// </summary>
public sealed class SecurityConfigurationTests(NotificationApiFixture fixture) : IClassFixture<NotificationApiFixture>
{
    [Fact]
    public void EachScheme_AcceptsOnlyItsOwnAudience()
    {
        var options = fixture.Factory.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();

        var customer = options.Get("customer").TokenValidationParameters;
        var merchant = options.Get("merchant").TokenValidationParameters;
        var service = options.Get("service").TokenValidationParameters;

        Assert.Equal(["ec-storefront"], customer.ValidAudiences);
        Assert.Equal(["ec-merchant"], merchant.ValidAudiences);
        Assert.Equal(["notification-api"], service.ValidAudiences);
        Assert.All(new[] { customer, merchant, service }, parameters =>
        {
            Assert.Equal(NotificationApiFixture.Issuer, parameters.ValidIssuer);
            Assert.Equal(["at+jwt"], parameters.ValidTypes);
            Assert.Equal(["RS256"], parameters.ValidAlgorithms);
        });
    }

    [Fact]
    public async Task TheFallbackPolicy_DeniesEveryEndpointThatStatesNoPolicy()
    {
        var provider = fixture.Factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        var authorization = fixture.Factory.Services.GetRequiredService<IAuthorizationService>();
        var fallback = await provider.GetFallbackPolicyAsync();

        Assert.NotNull(fallback);
        var authenticated = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim("sub", "someone")], "test"));
        var result = await authorization.AuthorizeAsync(authenticated, fallback);

        Assert.False(result.Succeeded);
    }
}

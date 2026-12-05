using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Api;

/// <summary>
/// The two-scheme design (ADR-037 section 7): a wrong-audience token must fail <i>authentication</i> (401), which needs one
/// scheme per audience group and each policy bound to its own scheme. The behaviour tests with real tokens come with the
/// endpoints; this pins the wiring they rely on.
/// </summary>
public sealed class SecurityConfigurationTests(FulfillmentApiFixture fixture) : IClassFixture<FulfillmentApiFixture>
{
    [Fact]
    public void EachScheme_AcceptsOnlyItsOwnAudience()
    {
        var options = fixture.Factory.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();

        var merchant = options.Get("merchant").TokenValidationParameters;
        var customer = options.Get("customer").TokenValidationParameters;

        Assert.Equal(["ec-merchant"], merchant.ValidAudiences);
        Assert.Equal(["ec-storefront"], customer.ValidAudiences);
        Assert.Equal(FulfillmentApiFixture.Issuer, merchant.ValidIssuer);
        Assert.Equal(FulfillmentApiFixture.Issuer, customer.ValidIssuer);
        Assert.Equal(["at+jwt"], merchant.ValidTypes);
        Assert.Equal(["RS256"], customer.ValidAlgorithms);
    }

    [Theory]
    [InlineData("merchant-user", "merchant")]
    [InlineData("customer", "customer")]
    public async Task EachPolicy_IsBoundToItsOwnSchemeOnly(string policyName, string scheme)
    {
        var provider = fixture.Factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();

        var policy = await provider.GetPolicyAsync(policyName);

        Assert.NotNull(policy);
        Assert.Equal([scheme], policy.AuthenticationSchemes);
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

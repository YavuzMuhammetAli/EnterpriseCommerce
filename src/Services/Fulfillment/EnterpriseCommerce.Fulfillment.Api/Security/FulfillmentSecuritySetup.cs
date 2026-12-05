using EnterpriseCommerce.BuildingBlocks.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace EnterpriseCommerce.Fulfillment.Api.Security;

/// <summary>
/// Authentication and authorization of the service (ADR-017 section 4, ADR-037 section 7).
/// </summary>
/// <remarks>
/// <para>
/// <b>Two JWT bearer schemes</b> validate access tokens locally (<see cref="ResourceServerAuthentication"/>): the
/// <c>merchant</c> scheme accepts only the merchant audiences (<c>ec-merchant</c>), the <c>customer</c> scheme only the
/// customer audiences (<c>ec-storefront</c>). Each route group's policy is bound to its own scheme, so a token of the other
/// audience fails <i>authentication</i> and answers <c>401</c>. With one scheme accepting both audiences it would
/// authenticate and then fail the policy as <c>403</c>: a single scheme is not allowed here.
/// </para>
/// <para>
/// The fallback policy denies every endpoint that states no policy (health checks and the development OpenAPI document are
/// anonymous explicitly), so a new endpoint fails closed until it names its policy. Merchant access to a tenant is then
/// decided per request from Tenant &amp; Merchant's verdict (ADR-025), and a customer sees only their own order.
/// </para>
/// </remarks>
internal static class FulfillmentSecuritySetup
{
    /// <summary>The authentication scheme of merchant tokens.</summary>
    public const string MerchantScheme = "merchant";

    /// <summary>The authentication scheme of storefront customer tokens.</summary>
    public const string CustomerScheme = "customer";

    /// <summary>A merchant user (an authenticated user token of a merchant audience).</summary>
    public const string MerchantUserPolicy = "merchant-user";

    /// <summary>A storefront customer (an authenticated user token of a customer audience).</summary>
    public const string CustomerPolicy = "customer";

    public static WebApplicationBuilder AddFulfillmentSecurity(this WebApplicationBuilder builder)
    {
        var authentication = builder.Configuration.GetSection(FulfillmentAuthenticationSettings.SectionName).Get<FulfillmentAuthenticationSettings>()
            ?? new FulfillmentAuthenticationSettings();

        var problems = authentication.Validate(builder.Environment.IsDevelopment()).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Fulfillment security configuration: {string.Join(" ", problems)}");
        }

        var merchantAudiences = authentication.EffectiveMerchantAudiences;
        var customerAudiences = authentication.EffectiveCustomerAudiences;
        var requireHttps = !builder.Environment.IsDevelopment();

        // The merchant scheme is the default only so that an anonymous request to an authorized endpoint has a scheme to
        // challenge with (401); every policy names its own scheme.
        builder.Services.AddAuthentication(MerchantScheme)
            .AddResourceServerJwtBearerScheme(
                MerchantScheme,
                new ResourceServerTokenSettings(authentication.Issuer!, authentication.MetadataAddress, [.. merchantAudiences], requireHttps))
            .AddResourceServerJwtBearerScheme(
                CustomerScheme,
                new ResourceServerTokenSettings(authentication.Issuer!, authentication.MetadataAddress, [.. customerAudiences], requireHttps));

        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build())
            .AddPolicy(MerchantUserPolicy, policy => policy
                .AddAuthenticationSchemes(MerchantScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context =>
                    merchantAudiences.Any(audience => CallerClaims.HasAudience(context.User, audience))
                    && CallerClaims.UserSubjectOf(context.User) is not null))
            .AddPolicy(CustomerPolicy, policy => policy
                .AddAuthenticationSchemes(CustomerScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context =>
                    customerAudiences.Any(audience => CallerClaims.HasAudience(context.User, audience))
                    && CallerClaims.UserSubjectOf(context.User) is not null));

        return builder;
    }
}

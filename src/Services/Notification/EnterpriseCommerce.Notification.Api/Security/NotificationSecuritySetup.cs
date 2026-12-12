using EnterpriseCommerce.BuildingBlocks.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace EnterpriseCommerce.Notification.Api.Security;

/// <summary>
/// Authentication and authorization of the service (ADR-017 section 4, NOTIFICATION_API_CONTRACT.md section 2).
/// </summary>
/// <remarks>
/// <para>
/// <b>Three JWT bearer schemes</b> validate access tokens locally (<see cref="ResourceServerAuthentication"/>): the
/// <c>customer</c> scheme accepts only the storefront audience, the <c>merchant</c> scheme only the merchant audience, and
/// the <c>service</c> scheme only Notification's own service audience. Each route group's policy is bound to its own
/// scheme, so a token of another audience fails <i>authentication</i> and answers <c>401</c>, not <c>403</c>. The policies
/// themselves are declared with the endpoints (history and preferences in M7); the security-email intake's is here.
/// </para>
/// <para>
/// The fallback policy denies every endpoint that states no policy (health checks and the development OpenAPI document are
/// anonymous explicitly), so a new endpoint fails closed until it names its policy.
/// </para>
/// </remarks>
internal static class NotificationSecuritySetup
{
    /// <summary>The authentication scheme of merchant user tokens.</summary>
    public const string MerchantScheme = "merchant";

    /// <summary>The authentication scheme of storefront customer tokens.</summary>
    public const string CustomerScheme = "customer";

    /// <summary>The authentication scheme of service tokens (the internal endpoint).</summary>
    public const string ServiceScheme = "service";

    /// <summary>The allow-listed service caller of the security-email intake (ADR-042 section 1).</summary>
    public const string SecurityEmailServicePolicy = "security-email-service";

    public static WebApplicationBuilder AddNotificationSecurity(this WebApplicationBuilder builder)
    {
        var authentication = builder.Configuration.GetSection(NotificationAuthenticationSettings.SectionName).Get<NotificationAuthenticationSettings>()
            ?? new NotificationAuthenticationSettings();

        var callers = builder.Configuration.GetSection(SecurityEmailCallerSettings.SectionName).Get<SecurityEmailCallerSettings>()
            ?? new SecurityEmailCallerSettings();

        var problems = authentication.Validate(builder.Environment.IsDevelopment()).Concat(callers.Validate()).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Notification security configuration: {string.Join(" ", problems)}");
        }

        var requireHttps = !builder.Environment.IsDevelopment();

        // The customer scheme is the default only so that an anonymous request to an authorized endpoint has a scheme to
        // challenge with (401); every policy names its own scheme.
        builder.Services.AddAuthentication(CustomerScheme)
            .AddResourceServerJwtBearerScheme(
                CustomerScheme,
                new ResourceServerTokenSettings(authentication.Issuer!, authentication.MetadataAddress, [.. authentication.EffectiveCustomerAudiences], requireHttps))
            .AddResourceServerJwtBearerScheme(
                MerchantScheme,
                new ResourceServerTokenSettings(authentication.Issuer!, authentication.MetadataAddress, [.. authentication.EffectiveMerchantAudiences], requireHttps))
            .AddResourceServerJwtBearerScheme(
                ServiceScheme,
                new ResourceServerTokenSettings(authentication.Issuer!, authentication.MetadataAddress, [authentication.EffectiveServiceAudience], requireHttps));

        var securityEmailClients = callers.AllowedClientIds.ToHashSet(StringComparer.Ordinal);
        var serviceAudience = authentication.EffectiveServiceAudience;

        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build())
            .AddPolicy(SecurityEmailServicePolicy, policy => policy
                .AddAuthenticationSchemes(ServiceScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context =>
                    CallerClaims.HasAudience(context.User, serviceAudience)
                    && CallerClaims.HasScope(context.User, SecurityEmailCallerSettings.Scope)
                    && CallerClaims.ServiceClientOf(context.User) is { } client
                    && securityEmailClients.Contains(client)));

        return builder;
    }
}

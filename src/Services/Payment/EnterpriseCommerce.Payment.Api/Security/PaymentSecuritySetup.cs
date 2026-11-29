using System.Security.Claims;
using EnterpriseCommerce.BuildingBlocks.Authentication;
using EnterpriseCommerce.Payment.Domain.Payments;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace EnterpriseCommerce.Payment.Api.Security;

/// <summary>
/// Authentication and authorization of the service (ADR-017 section 4, ADR-034 section 2).
/// </summary>
/// <remarks>
/// <para>
/// One JWT bearer scheme validates every access token locally (<see cref="ResourceServerAuthentication"/>): the service
/// audience <c>payment-api</c> or a customer audience (<c>ec-storefront</c>) is required. A token that fails validation
/// answers <c>401</c>.
/// </para>
/// <para>
/// Two policies separate the callers: the allow-listed service client of the internal API, and storefront customers.
/// A service token is never accepted where a customer is required, nor the reverse, and both answer <c>403</c>. Every
/// other endpoint requires an authenticated caller by default (fallback policy), so a new endpoint fails closed until it
/// states its policy. A payment is visible only to its creating client and to the customer Order named.
/// </para>
/// </remarks>
internal static class PaymentSecuritySetup
{
    /// <summary>An authenticated storefront customer.</summary>
    public const string CustomerPolicy = "customer";

    /// <summary>The allow-listed service caller of the internal payment API.</summary>
    public const string PaymentServicePolicy = "payment-service";

    public static WebApplicationBuilder AddPaymentSecurity(this WebApplicationBuilder builder)
    {
        var authentication = builder.Configuration.GetSection(PaymentAuthenticationSettings.SectionName).Get<PaymentAuthenticationSettings>()
            ?? new PaymentAuthenticationSettings();
        var payments = builder.Configuration.GetSection(PaymentClientSettings.SectionName).Get<PaymentClientSettings>()
            ?? new PaymentClientSettings();

        var problems = authentication.Validate(builder.Environment.IsDevelopment()).Concat(payments.Validate()).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Payment security configuration: {string.Join(" ", problems)}");
        }

        var paymentClients = payments.AllowedClientIds.ToHashSet(StringComparer.Ordinal);
        var userAudiences = authentication.EffectiveUserAudiences;
        builder.Services.AddSingleton(new CustomerAudiences(userAudiences));

        builder.Services.AddResourceServerJwtBearer(new ResourceServerTokenSettings(
            authentication.Issuer!,
            authentication.MetadataAddress,
            [authentication.ServiceAudience, .. userAudiences],
            RequireHttpsMetadata: !builder.Environment.IsDevelopment()));

        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme).RequireAuthenticatedUser().Build())
            .AddPolicy(CustomerPolicy, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => CustomerSubjectOf(context.User, userAudiences) is not null))
            .AddPolicy(PaymentServicePolicy, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context =>
                    CallerClaims.HasAudience(context.User, authentication.ServiceAudience)
                    && CallerClaims.HasScope(context.User, PaymentClientSettings.Scope)
                    && CallerClaims.ServiceClientOf(context.User) is { } client
                    && paymentClients.Contains(client)));

        return builder;
    }

    /// <summary>The customer's subject, or <c>null</c> when the principal is not a storefront customer.</summary>
    public static string? CustomerSubjectOf(ClaimsPrincipal user, IReadOnlyList<string> audiences) =>
        audiences.Any(audience => CallerClaims.HasAudience(user, audience))
        && CallerClaims.UserSubjectOf(user) is { } subject
        && PaymentReferences.IsValidSubject(subject)
            ? subject
            : null;
}

/// <summary>The accepted customer audiences, for the endpoints that read the subject.</summary>
internal sealed record CustomerAudiences(IReadOnlyList<string> Values);

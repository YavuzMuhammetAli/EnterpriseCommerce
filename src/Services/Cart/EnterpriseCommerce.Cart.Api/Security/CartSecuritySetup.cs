using System.Security.Claims;
using EnterpriseCommerce.BuildingBlocks.Authentication;
using EnterpriseCommerce.Cart.Domain.Carts;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace EnterpriseCommerce.Cart.Api.Security;

/// <summary>
/// Authentication and authorization of the service (ADR-017 section 4, ADR-029 section 1).
/// </summary>
/// <remarks>
/// <para>
/// One JWT bearer scheme validates every access token locally (<see cref="ResourceServerAuthentication"/>) and accepts
/// the customer audiences, <c>ec-storefront</c> by default, and the service audience <c>cart-api</c> of the internal
/// checkout hand-off (ADR-032 section 4): a merchant-portal or admin token fails validation and answers <c>401</c>.
/// </para>
/// <para>
/// The <see cref="CustomerPolicy"/> then requires a user token (<c>ec_ptype=user</c>, a subject, a client that is not a
/// <c>svc-</c> client); any other token, a service token among them, answers <c>403</c>. The
/// <see cref="CheckoutServicePolicy"/> requires an allow-listed service client with the checkout scope; a customer
/// token answers <c>403</c> there. Every other endpoint requires an authenticated caller by default (fallback policy),
/// so a new endpoint fails closed until it states its policy. On the customer endpoints the cart is always the
/// subject's own: no request value names an owner.
/// </para>
/// </remarks>
internal static class CartSecuritySetup
{
    /// <summary>An authenticated storefront customer.</summary>
    public const string CustomerPolicy = "customer";

    /// <summary>The allow-listed service caller of the internal checkout hand-off (ADR-032).</summary>
    public const string CheckoutServicePolicy = "checkout-service";

    public static WebApplicationBuilder AddCartSecurity(this WebApplicationBuilder builder)
    {
        var authentication = builder.Configuration.GetSection(CartAuthenticationSettings.SectionName).Get<CartAuthenticationSettings>()
            ?? new CartAuthenticationSettings();

        var checkout = builder.Configuration.GetSection(CheckoutClientSettings.SectionName).Get<CheckoutClientSettings>()
            ?? new CheckoutClientSettings();

        var problems = authentication.Validate(builder.Environment.IsDevelopment()).Concat(checkout.Validate()).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Cart security configuration: {string.Join(" ", problems)}");
        }

        var userAudiences = authentication.EffectiveUserAudiences;
        var checkoutClients = checkout.AllowedClientIds.ToHashSet(StringComparer.Ordinal);
        builder.Services.AddSingleton(new CustomerAudiences(userAudiences));

        builder.Services.AddResourceServerJwtBearer(new ResourceServerTokenSettings(
            authentication.Issuer!,
            authentication.MetadataAddress,
            [.. userAudiences, authentication.ServiceAudience],
            RequireHttpsMetadata: !builder.Environment.IsDevelopment()));

        builder.Services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme).RequireAuthenticatedUser().Build())
            .AddPolicy(CustomerPolicy, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => CustomerSubjectOf(context.User, userAudiences) is not null))
            .AddPolicy(CheckoutServicePolicy, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context =>
                    CallerClaims.HasAudience(context.User, authentication.ServiceAudience)
                    && CallerClaims.HasScope(context.User, CheckoutClientSettings.Scope)
                    && CallerClaims.ServiceClientOf(context.User) is { } client
                    && checkoutClients.Contains(client)));

        return builder;
    }

    /// <summary>The customer's subject, or <c>null</c> when the principal is not a storefront customer.</summary>
    public static string? CustomerSubjectOf(ClaimsPrincipal user, IReadOnlyList<string> audiences) =>
        audiences.Any(audience => CallerClaims.HasAudience(user, audience))
        && CallerClaims.UserSubjectOf(user) is { } subject
        && CustomerSubject.IsValid(subject)
            ? subject
            : null;
}

/// <summary>The accepted customer audiences, for the endpoints that read the subject.</summary>
internal sealed record CustomerAudiences(IReadOnlyList<string> Values);

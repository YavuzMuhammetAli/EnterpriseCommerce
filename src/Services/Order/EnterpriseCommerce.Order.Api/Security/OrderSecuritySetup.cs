using System.Security.Claims;
using EnterpriseCommerce.BuildingBlocks.Authentication;
using EnterpriseCommerce.Order.Domain.Orders;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace EnterpriseCommerce.Order.Api.Security;

/// <summary>
/// Authentication and authorization of the service (ADR-017 section 4, ADR-031 section 9).
/// </summary>
/// <remarks>
/// <para>
/// One JWT bearer scheme validates every access token locally (<see cref="ResourceServerAuthentication"/>) and accepts
/// the customer audiences, <c>ec-storefront</c> by default, and the service audience <c>order-api</c> of the two
/// internal endpoints (ADR-038 section 1, ADR-043 section 1): a merchant-portal or admin token fails validation and answers <c>401</c>.
/// </para>
/// <para>
/// The <see cref="CustomerPolicy"/> requires a user token of a customer audience (<c>ec_ptype=user</c>, a subject, a
/// client that is not a <c>svc-</c> client), and the <see cref="FulfillmentSnapshotServicePolicy"/> requires the
/// service audience, the scope and an allow-listed <c>svc-</c> client. A service token never reaches a customer route
/// and a user token never reaches the internal one: both answer <c>403</c>. Every other endpoint requires an authenticated caller by
/// default (fallback policy), so a new endpoint fails closed until it states its policy. An order is always the
/// subject's own: no request value names an owner.
/// </para>
/// </remarks>
internal static class OrderSecuritySetup
{
    /// <summary>An authenticated storefront customer.</summary>
    public const string CustomerPolicy = "customer";

    /// <summary>The allow-listed service caller of the internal fulfillment snapshot.</summary>
    public const string FulfillmentSnapshotServicePolicy = "fulfillment-snapshot-service";

    /// <summary>The allow-listed service caller of the internal notification context (ADR-043 section 1).</summary>
    public const string NotificationContextServicePolicy = "notification-context-service";

    public static WebApplicationBuilder AddOrderSecurity(this WebApplicationBuilder builder)
    {
        var authentication = builder.Configuration.GetSection(OrderAuthenticationSettings.SectionName).Get<OrderAuthenticationSettings>()
            ?? new OrderAuthenticationSettings();

        var snapshots = builder.Configuration.GetSection(FulfillmentSnapshotSettings.SectionName).Get<FulfillmentSnapshotSettings>()
            ?? new FulfillmentSnapshotSettings();

        var contexts = builder.Configuration.GetSection(NotificationContextSettings.SectionName).Get<NotificationContextSettings>()
            ?? new NotificationContextSettings();

        var problems = authentication.Validate(builder.Environment.IsDevelopment()).Concat(snapshots.Validate()).Concat(contexts.Validate()).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Order security configuration: {string.Join(" ", problems)}");
        }

        var snapshotClients = snapshots.AllowedClientIds.ToHashSet(StringComparer.Ordinal);
        var contextClients = contexts.AllowedClientIds.ToHashSet(StringComparer.Ordinal);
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
            .AddPolicy(FulfillmentSnapshotServicePolicy, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context =>
                    CallerClaims.HasAudience(context.User, authentication.ServiceAudience)
                    && CallerClaims.HasScope(context.User, FulfillmentSnapshotSettings.Scope)
                    && CallerClaims.ServiceClientOf(context.User) is { } client
                    && snapshotClients.Contains(client)))
            .AddPolicy(NotificationContextServicePolicy, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context =>
                    CallerClaims.HasAudience(context.User, authentication.ServiceAudience)
                    && CallerClaims.HasScope(context.User, NotificationContextSettings.Scope)
                    && CallerClaims.ServiceClientOf(context.User) is { } client
                    && contextClients.Contains(client)));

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

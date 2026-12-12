using EnterpriseCommerce.BuildingBlocks.Authentication;
using EnterpriseCommerce.TenantMerchant.Api.Security;
using EnterpriseCommerce.TenantMerchant.Application.Tenants;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace EnterpriseCommerce.TenantMerchant.Api.Tenants;

/// <summary>One recipient: a subject and its role (<c>MerchantOwner</c> or <c>MerchantAdmin</c>), nothing else.</summary>
internal sealed record NotificationRecipientResponse(string SubjectId, string Role);

/// <summary>The recipients of a tenant's merchant notifications.</summary>
internal sealed record NotificationRecipientsResponse(Guid TenantId, IReadOnlyList<NotificationRecipientResponse> Recipients);

/// <summary>
/// Internal notification recipients for Notification (ADR-043 section 3, TENANT_MERCHANT_API_CONTRACT.md section 3.4): the
/// active Owners and Admins of an active tenant.
/// </summary>
/// <remarks>
/// Its own route group with its own policy. Every answer, a problem included, is <c>no-store</c>: the subjects are
/// personal data, and they are never logged. The Gateway never routes <c>/internal/**</c>.
/// </remarks>
internal static class InternalNotificationRecipientsEndpoints
{
    public static IEndpointRouteBuilder MapInternalNotificationRecipientsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGroup("/internal/v1/tenants/{tenantId:guid}/notification-recipients")
            .RequireAuthorization(TenantMerchantSecuritySetup.NotificationRecipientsServicePolicy)
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return await next(context);
            })
            .MapGet("/", ListAsync);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(
        HttpContext httpContext,
        Guid tenantId,
        ListNotificationRecipientsHandler handler,
        CancellationToken cancellationToken)
    {
        // The policy already requires an allow-listed service client; the endpoint never proceeds without one.
        if (CallerClaims.ServiceClientOf(httpContext.User) is null)
        {
            return Results.Forbid(authenticationSchemes: [JwtBearerDefaults.AuthenticationScheme]);
        }

        // An unknown tenant and a tenant that is not active answer the same: a closed tenant receives nothing.
        var recipients = await handler.HandleAsync(tenantId, cancellationToken);
        return recipients is null
            ? Problems.TenantNotFound()
            : Results.Ok(new NotificationRecipientsResponse(
                tenantId,
                [.. recipients.Select(recipient => new NotificationRecipientResponse(recipient.SubjectId, recipient.Role.ToString()))]));
    }
}

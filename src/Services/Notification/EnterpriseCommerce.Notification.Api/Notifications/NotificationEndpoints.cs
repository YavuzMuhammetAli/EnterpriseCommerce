using EnterpriseCommerce.BuildingBlocks.Authentication;
using EnterpriseCommerce.Notification.Api.Common;
using EnterpriseCommerce.Notification.Api.Hosting;
using EnterpriseCommerce.Notification.Api.Security;
using EnterpriseCommerce.Notification.Application.Notifications;
using Microsoft.AspNetCore.Mvc;

namespace EnterpriseCommerce.Notification.Api.Notifications;

/// <summary>
/// The customer's history (NOTIFICATION_API_CONTRACT.md section 3). The subject comes from the token only. The view never
/// holds an address, a body, a provider ID or an error, and another subject's notification is indistinguishable from an
/// unknown one.
/// </summary>
internal static class NotificationEndpoints
{
    public const string Path = "/api/v1/notifications";

    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Path)
            .RequireAuthorization(NotificationSecuritySetup.CustomerPolicy)
            .WithRequestSizeLimit()
            .WithSubjectRateLimit();

        group.MapGet(string.Empty, ListAsync);
        group.MapGet("{id}", GetAsync);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(
        HttpContext httpContext,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        NotificationQueries queries,
        CancellationToken cancellationToken)
    {
        if (CallerClaims.UserSubjectOf(httpContext.User) is not { } subject)
        {
            return Results.Forbid(authenticationSchemes: [NotificationSecuritySetup.CustomerScheme]);
        }

        var result = await queries.ListAsync(subject, page, pageSize, cancellationToken);
        return result.Status == QueryStatus.Ok
            ? Results.Ok(new PageResponse<NotificationView>(result.Value!.Items, result.Value.PageNumber, result.Value.PageSize, result.Value.TotalCount))
            : Problems.Validation(result.Errors!.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
    }

    private static async Task<IResult> GetAsync(HttpContext httpContext, string id, NotificationQueries queries, CancellationToken cancellationToken)
    {
        if (CallerClaims.UserSubjectOf(httpContext.User) is not { } subject)
        {
            return Results.Forbid(authenticationSchemes: [NotificationSecuritySetup.CustomerScheme]);
        }

        // A malformed ID is as unknown as an absent one.
        var result = Guid.TryParse(id, out var notificationId)
            ? await queries.GetAsync(subject, notificationId, cancellationToken)
            : QueryResult<NotificationView>.NotFound;

        return result.Status == QueryStatus.Ok
            ? Results.Ok(result.Value)
            : Problems.Problem(StatusCodes.Status404NotFound, "notification-not-found", "The notification was not found.");
    }

    /// <summary>The paged answer (docs/api/README.md): <c>page</c> is the 1-based page number.</summary>
    internal sealed record PageResponse<T>(IReadOnlyList<T> Items, int Page, int PageSize, long TotalCount);
}

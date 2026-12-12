using System.Text.Json.Serialization;
using EnterpriseCommerce.BuildingBlocks.Authentication;
using EnterpriseCommerce.Notification.Api.Common;
using EnterpriseCommerce.Notification.Api.Hosting;
using EnterpriseCommerce.Notification.Api.Security;
using EnterpriseCommerce.Notification.Application.Preferences;

namespace EnterpriseCommerce.Notification.Api.Preferences;

/// <summary>
/// The subject's preferences (NOTIFICATION_API_CONTRACT.md section 4). Both user audiences are accepted, each through its own
/// scheme, and both name the same subject. The tag covers every category.
/// </summary>
internal static class PreferenceEndpoints
{
    public const string Path = "/api/v1/notifications/preferences";

    public static IEndpointRouteBuilder MapPreferenceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Path)
            .RequireAuthorization(NotificationSecuritySetup.PreferencesPolicy)
            .WithRequestSizeLimit()
            .WithSubjectRateLimit();

        group.MapGet(string.Empty, GetAsync);
        group.MapPut("{category}", ChangeAsync);
        return endpoints;
    }

    private static async Task<IResult> GetAsync(HttpContext httpContext, PreferenceCommands commands, CancellationToken cancellationToken)
    {
        if (CallerClaims.UserSubjectOf(httpContext.User) is not { } subject)
        {
            return Results.Forbid(authenticationSchemes: [NotificationSecuritySetup.CustomerScheme, NotificationSecuritySetup.MerchantScheme]);
        }

        return Respond(httpContext, await commands.GetAsync(subject, cancellationToken));
    }

    private static async Task<IResult> ChangeAsync(
        HttpContext httpContext,
        string category,
        PreferenceBody body,
        PreferenceCommands commands,
        CancellationToken cancellationToken)
    {
        if (CallerClaims.UserSubjectOf(httpContext.User) is not { } subject)
        {
            return Results.Forbid(authenticationSchemes: [NotificationSecuritySetup.CustomerScheme, NotificationSecuritySetup.MerchantScheme]);
        }

        var result = await commands.UpdateAsync(
            subject,
            category,
            body.Enabled,
            EntityTags.ReadIfMatch(httpContext.Request),
            CorrelationIdMiddleware.Get(httpContext),
            cancellationToken);

        return result.Status switch
        {
            PreferenceStatus.Ok => Respond(httpContext, result.Value!),
            PreferenceStatus.Invalid => Problems.Validation(result.Errors!.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)),
            PreferenceStatus.CategoryNotFound => Problems.Problem(StatusCodes.Status404NotFound, "category-not-found", "The category was not found."),
            PreferenceStatus.Mandatory => Problems.Problem(StatusCodes.Status409Conflict, "category-mandatory", "A mandatory category cannot be changed."),
            PreferenceStatus.PreconditionRequired => Problems.Problem(StatusCodes.Status428PreconditionRequired, "precondition-required", "The If-Match header is required."),
            _ => Problems.Problem(StatusCodes.Status412PreconditionFailed, "precondition-failed", "The If-Match tag is not current."),
        };
    }

    private static IResult Respond(HttpContext httpContext, PreferencesView view)
    {
        httpContext.Response.Headers.ETag = EntityTags.Of(view.Version);
        return Results.Ok(new PreferencesResponse(view.Categories));
    }

    /// <summary>The request body. An unknown member is rejected, so that no caller believes an extra field is honored.</summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record PreferenceBody(bool? Enabled);

    internal sealed record PreferencesResponse(IReadOnlyList<CategoryPreferenceView> Categories);
}

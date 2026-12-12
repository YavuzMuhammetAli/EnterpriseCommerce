using System.Text.Json.Serialization;
using EnterpriseCommerce.BuildingBlocks.Authentication;
using EnterpriseCommerce.Notification.Api.Common;
using EnterpriseCommerce.Notification.Api.Hosting;
using EnterpriseCommerce.Notification.Api.Security;
using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Application.Intake;

namespace EnterpriseCommerce.Notification.Api.SecurityEmails;

/// <summary>
/// The internal security-email intake, <c>POST /internal/v1/security-emails</c> (ADR-042, NOTIFICATION_API_CONTRACT.md
/// section 6). Allow-listed service callers only; never routed by the Gateway.
/// </summary>
/// <remarks>
/// The request holds an address and a credential (the link), so nothing here logs, echoes or measures either of them: the
/// answers name a member, never its value, and the only metric is the outcome. A mismatching repeat answers <c>422</c>,
/// never <c>409</c>, because Identity reads <c>409</c> as accepted (ADR-042 section 3).
/// </remarks>
internal static class SecurityEmailEndpoints
{
    public const string Path = "/internal/v1/security-emails";

    public static IEndpointRouteBuilder MapSecurityEmailEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Path, HandoverAsync)
            .RequireAuthorization(NotificationSecuritySetup.SecurityEmailServicePolicy)
            .WithRequestSizeLimit(RequestLimits.MaxSecurityEmailBodyBytes)
            .AddEndpointFilter(async (context, next) =>
            {
                // The answer names a notification of a credential mail: no shared cache may keep any answer, a problem included.
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return await next(context);
            });
        return endpoints;
    }

    private static async Task<IResult> HandoverAsync(
        HttpContext httpContext,
        SecurityEmailBody body,
        AcceptSecurityEmail intake,
        IDeliveryWakeSignal wakeSignal)
    {
        // The policy guarantees an allowed service client. Checked again so that a misconfiguration never records no caller.
        if (CallerClaims.ServiceClientOf(httpContext.User) is not { } clientId)
        {
            return Results.Forbid(authenticationSchemes: [NotificationSecuritySetup.ServiceScheme]);
        }

        var request = new SecurityEmailRequest(
            clientId,
            httpContext.Request.Headers["Idempotency-Key"] is [{ } key] ? key : null,
            body.DeliveryId,
            body.Purpose,
            body.Recipient,
            body.Link,
            body.ExpiresAtUtc,
            CorrelationIdMiddleware.Get(httpContext));

        var result = await intake.AcceptAsync(request, httpContext.RequestAborted);
        switch (result.Kind)
        {
            case SecurityEmailResultKind.New:
                NotificationMetrics.RecordHandover("accepted");
                wakeSignal.Wake();
                return Results.Json(Answer(result), statusCode: StatusCodes.Status202Accepted);
            case SecurityEmailResultKind.Replay:
                NotificationMetrics.RecordHandover("replayed");
                return Results.Ok(Answer(result));
            case SecurityEmailResultKind.KeyReuse:
                NotificationMetrics.RecordHandover("key-reuse");
                return Problems.Problem(
                    StatusCodes.Status422UnprocessableEntity,
                    "idempotency-key-reuse",
                    "The idempotency key was used with different content.");
            default:
                NotificationMetrics.RecordHandover("invalid");
                return Problems.Validation(result.Errors!.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
        }
    }

    private static SecurityEmailAnswer Answer(SecurityEmailResult result) => new(result.NotificationId!.Value, result.Status!.Value.ToString());

    /// <summary>The request body. Unknown members are rejected, so that no caller believes an extra field is honored.</summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record SecurityEmailBody(Guid? DeliveryId, string? Purpose, string? Recipient, string? Link, DateTimeOffset? ExpiresAtUtc)
    {
        /// <summary>The body holds an address and a credential, so it never prints them.</summary>
        public override string ToString() => "SecurityEmailBody";
    }

    internal sealed record SecurityEmailAnswer(Guid NotificationId, string Status);
}

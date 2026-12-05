using EnterpriseCommerce.Fulfillment.Application.Common;

namespace EnterpriseCommerce.Fulfillment.Api.Common;

/// <summary>
/// RFC 9457 problem responses of the Fulfillment API (FULFILLMENT_API_CONTRACT.md section 8). The <c>type</c> URIs follow the
/// placeholder scheme of IDENTITY_API_CONTRACT.md section 1.4.
/// </summary>
internal static class Problems
{
    public const string TypeBase = "https://errors.enterprisecommerce.example/fulfillment/";

    public static IResult Validation(IDictionary<string, string[]> errors) =>
        Results.ValidationProblem(errors, title: "One or more validation errors occurred.", type: TypeBase + "validation-failed");

    /// <summary>Maps a failed use case to its problem (FULFILLMENT_API_CONTRACT.md section 8).</summary>
    public static IResult For<T>(CommandResult<T> result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Status switch
        {
            CommandStatus.Invalid => Validation(result.Errors!.ToDictionary()),
            CommandStatus.TenantNotVisible => Problem(StatusCodes.Status404NotFound, "tenant-not-found", "The tenant was not found."),
            CommandStatus.PermissionDenied => Problem(StatusCodes.Status403Forbidden, "permission-denied", "Your membership does not allow this operation."),
            CommandStatus.NotFound => Problem(StatusCodes.Status404NotFound, "fulfillment-not-found", "The fulfillment was not found."),
            CommandStatus.PreconditionRequired => Problem(StatusCodes.Status428PreconditionRequired, "precondition-required", "The If-Match header is required."),
            CommandStatus.PreconditionFailed => Problem(
                StatusCodes.Status412PreconditionFailed, "precondition-failed", "The If-Match tag is malformed, weak, a wildcard or not the current version."),
            CommandStatus.InvalidTransition => Problem(
                StatusCodes.Status409Conflict, "invalid-transition", "The fulfillment's status does not allow this action.",
                ("currentStatus", result.CurrentStatus), ("action", result.Action)),
            CommandStatus.ShipmentRequired => Problem(
                StatusCodes.Status409Conflict, "shipment-required", "The fulfillment has no registered shipment.",
                ("currentStatus", result.CurrentStatus), ("action", result.Action)),
            CommandStatus.ConcurrencyConflict => Problem(
                StatusCodes.Status409Conflict, "concurrency-conflict", "A concurrent change was made. Read the fulfillment and try again."),
            _ => throw new InvalidOperationException($"No problem is defined for {result.Status}."),
        };
    }

    public static IResult Problem(int status, string code, string title, params (string Name, object? Value)[] extensions) =>
        Results.Problem(
            statusCode: status,
            title: title,
            type: TypeBase + code,
            extensions: extensions.Length == 0 ? null : extensions.ToDictionary(extension => extension.Name, extension => extension.Value, StringComparer.Ordinal));
}

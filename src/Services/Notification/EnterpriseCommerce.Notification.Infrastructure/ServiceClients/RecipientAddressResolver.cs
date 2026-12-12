using System.Text.Json;
using EnterpriseCommerce.Notification.Application.Delivery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.Infrastructure.ServiceClients;

/// <summary>
/// Calls <c>GET /internal/v1/accounts/{accountId}/notification-address</c> at Identity (ADR-043 sections 2 and 4) and
/// classifies every answer. The address exists only in memory for one delivery attempt: it is never stored, and neither it,
/// the subject nor a token is ever logged.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>200</c> <c>Deliverable</c> with a well-formed <c>email</c>: <see cref="AddressKind.Deliverable" />.</item>
/// <item><c>200</c> <c>Unverified</c> or <c>Inactive</c>: those kinds. An <c>email</c> that comes with them is ignored and dropped.</item>
/// <item><c>404</c>: <see cref="AddressKind.NotFound" />, an unknown account. A subject that is not an account ID (not a GUID)
/// cannot be one, and is answered the same without a call.</item>
/// <item>A <c>200</c> that is not the documented shape (an unknown <c>result</c>, <c>Deliverable</c> without a usable address,
/// an oversized or unreadable body): <see cref="AddressKind.Deliverable" /> with no address, which the delivery processor
/// reads as a contract violation (<c>RequiresIntervention</c>). Nothing is sent.</item>
/// <item>Everything else: <see cref="AddressKind.Unavailable" />, a deferral.</item>
/// </list>
/// </remarks>
internal sealed partial class RecipientAddressResolver(
    HttpClient httpClient,
    NotificationServiceTokenProvider tokens,
    IOptions<RecipientAddressOptions> options,
    IOptions<ServiceClientOptions> serviceClient,
    ILogger<RecipientAddressResolver> logger) : IRecipientAddressResolver
{
    private static readonly AddressAnswer Violation = new(AddressKind.Deliverable, null);

    public async Task<AddressAnswer> ResolveAsync(string subject, string? correlationId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(subject, "D", out var accountId) || accountId == Guid.Empty)
        {
            return AddressAnswer.Of(AddressKind.NotFound);
        }

        using var result = await InternalApiCaller.GetAsync(
            httpClient, tokens, RecipientAddressOptions.Scope, options.Value.BaseAddress, serviceClient.Value.IsSpecified,
            $"internal/v1/accounts/{accountId:D}/notification-address", RecipientAddressOptions.MaxResponseBytes, correlationId, cancellationToken);

        if (result.Failure == InternalCallFailure.None)
        {
            var answer = Parse(result.Body!.RootElement);
            if (answer is null)
            {
                LogContractViolation(logger);
                return Violation;
            }

            return answer;
        }

        if (result.Failure == InternalCallFailure.MalformedBody && result.StatusCode == 200)
        {
            LogContractViolation(logger);
            return Violation;
        }

        if (result.StatusCode == 404)
        {
            return AddressAnswer.Of(AddressKind.NotFound);
        }

        LogUnavailable(logger, result.Failure.ToString(), result.StatusCode ?? 0, result.Exception?.GetType().Name ?? string.Empty);
        return AddressAnswer.Of(AddressKind.Unavailable);
    }

    /// <summary>The answer as Identity stated it, or <c>null</c> when it is not the documented shape.</summary>
    internal static AddressAnswer? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        switch (result.GetString())
        {
            case "Unverified":
                return AddressAnswer.Of(AddressKind.Unverified);
            case "Inactive":
                return AddressAnswer.Of(AddressKind.Inactive);
            case "Deliverable":
                return root.TryGetProperty("email", out var email) && email.ValueKind == JsonValueKind.String && email.GetString() is { } address && IsAddress(address)
                    ? AddressAnswer.Deliverable(address)
                    : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// The shape of one plain address: at most 254 characters, one <c>@</c> with something on both sides, no white space,
    /// control character or list and display-name punctuation. It is a bound against injection into the message, not an
    /// address validator: Identity owns the address rules.
    /// </summary>
    internal static bool IsAddress(string value)
    {
        if (value.Length is 0 or > 254 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>' or ',' or ';' or '"' or '(' or ')' or '\\'))
        {
            return false;
        }

        var at = value.IndexOf('@', StringComparison.Ordinal);
        return at > 0 && at < value.Length - 1 && at <= 64 && value.IndexOf('@', at + 1) < 0;
    }

    [LoggerMessage(
        EventId = 10150,
        Level = LogLevel.Warning,
        Message = "No usable notification address from Identity ({Failure}, HTTP {StatusCode}, {ExceptionType}); the delivery is deferred")]
    private static partial void LogUnavailable(ILogger logger, string failure, int statusCode, string exceptionType);

    [LoggerMessage(
        EventId = 10151,
        Level = LogLevel.Error,
        Message = "Identity answered a notification address with a body that breaks its contract; the notification needs an operator")]
    private static partial void LogContractViolation(ILogger logger);
}

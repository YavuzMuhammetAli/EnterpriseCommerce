using System.Text.Json;
using EnterpriseCommerce.Notification.Application.Delivery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.Infrastructure.ServiceClients;

/// <summary>
/// Calls <c>GET /internal/v1/tenants/{tenantId}/notification-recipients</c> at Tenant &amp; Merchant (ADR-043 sections 3 and 4)
/// and classifies every answer. It never throws for a remote failure and never logs a subject or a token.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>200</c> with the documented shape (the asked tenant, subjects, the roles <c>MerchantOwner</c> and
/// <c>MerchantAdmin</c>): <see cref="DirectoryKind.Found" /> with the recipients, possibly none.</item>
/// <item><c>404 tenant-not-found</c>, recognized by the problem <c>type</c>: <see cref="DirectoryKind.TenantInactive" /> (an
/// unknown tenant and a tenant that is not active look the same).</item>
/// <item>A <c>200</c> that is not the documented shape: <see cref="DirectoryKind.Found" /> with one recipient whose subject is
/// empty, which the delivery processor reads as a contract violation (<c>RequiresIntervention</c>). Never a partial list:
/// one bad member makes the whole answer unusable, so no merchant is told on a guess.</item>
/// <item>Everything else: <see cref="DirectoryKind.Unavailable" />, a deferral.</item>
/// </list>
/// </remarks>
internal sealed partial class MerchantRecipientDirectory(
    HttpClient httpClient,
    NotificationServiceTokenProvider tokens,
    IOptions<MerchantRecipientsOptions> options,
    IOptions<ServiceClientOptions> serviceClient,
    ILogger<MerchantRecipientDirectory> logger) : IMerchantRecipientDirectory
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/tenant-merchant/";

    /// <summary>The marker of an unusable answer: the processor refuses a recipient without a subject.</summary>
    private static readonly MerchantRecipientsAnswer Violation = MerchantRecipientsAnswer.Found([new MerchantRecipient(string.Empty, MerchantRecipientRole.Owner)]);

    public async Task<MerchantRecipientsAnswer> GetAsync(Guid tenantId, string? correlationId, CancellationToken cancellationToken)
    {
        using var result = await InternalApiCaller.GetAsync(
            httpClient, tokens, MerchantRecipientsOptions.Scope, options.Value.BaseAddress, serviceClient.Value.IsSpecified,
            $"internal/v1/tenants/{tenantId:D}/notification-recipients", MerchantRecipientsOptions.MaxResponseBytes, correlationId, cancellationToken);

        if (result.Failure == InternalCallFailure.None)
        {
            if (Parse(result.Body!.RootElement, tenantId) is { } recipients)
            {
                return MerchantRecipientsAnswer.Found(recipients);
            }

            LogContractViolation(logger);
            return Violation;
        }

        if (result.Failure == InternalCallFailure.MalformedBody && result.StatusCode == 200)
        {
            LogContractViolation(logger);
            return Violation;
        }

        if (result.StatusCode == 404 && result.ProblemType == TypeBase + "tenant-not-found")
        {
            return MerchantRecipientsAnswer.TenantInactive;
        }

        LogUnavailable(logger, result.Failure.ToString(), result.StatusCode ?? 0, result.Exception?.GetType().Name ?? string.Empty);
        return MerchantRecipientsAnswer.Unavailable;
    }

    /// <summary>The recipients as Tenant &amp; Merchant stated them, or <c>null</c> when the answer is not the documented shape.</summary>
    internal static IReadOnlyList<MerchantRecipient>? Parse(JsonElement root, Guid tenantId)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("tenantId", out var tenant) || tenant.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(tenant.GetString(), "D", out var answered) || answered != tenantId
            || !root.TryGetProperty("recipients", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var recipients = new List<MerchantRecipient>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("subjectId", out var subject) || subject.ValueKind != JsonValueKind.String
                || subject.GetString() is not { Length: > 0 and <= 128 } subjectId || subjectId.Any(char.IsControl) || string.IsNullOrWhiteSpace(subjectId)
                || !item.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String
                || !TryRole(role.GetString(), out var parsed))
            {
                return null;
            }

            recipients.Add(new MerchantRecipient(subjectId, parsed));
        }

        return recipients;
    }

    private static bool TryRole(string? value, out MerchantRecipientRole role)
    {
        role = default;
        switch (value)
        {
            case "MerchantOwner":
                role = MerchantRecipientRole.Owner;
                return true;
            case "MerchantAdmin":
                role = MerchantRecipientRole.Admin;
                return true;
            default:
                return false;
        }
    }

    [LoggerMessage(
        EventId = 10140,
        Level = LogLevel.Warning,
        Message = "No usable notification recipients from Tenant & Merchant ({Failure}, HTTP {StatusCode}, {ExceptionType}); the delivery is deferred")]
    private static partial void LogUnavailable(ILogger logger, string failure, int statusCode, string exceptionType);

    [LoggerMessage(
        EventId = 10141,
        Level = LogLevel.Error,
        Message = "Tenant & Merchant answered the notification recipients with a body that breaks its contract; the notification needs an operator")]
    private static partial void LogContractViolation(ILogger logger);
}

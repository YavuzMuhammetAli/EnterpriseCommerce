using EnterpriseCommerce.Fulfillment.Application.Common;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Fulfillment.Application.Authorization;

/// <summary>What a merchant member may do in Fulfillment (ADR-037 section 7). Fulfillment's own permissions.</summary>
public enum FulfillmentPermission
{
    /// <summary>Read the tenant's fulfillments and their history.</summary>
    ViewFulfillments,

    /// <summary>Start, pack, register and amend the shipment, update tracking and dispatch.</summary>
    ProcessFulfillments,

    /// <summary>Confirm a delivery: a claim a customer may rely on, so a narrower permission.</summary>
    ConfirmDelivery,
}

/// <summary>
/// The role-permission table. Roles are Tenant &amp; Merchant's role names, received as strings in its verdict and never
/// read from a token. An unknown role (an open set) grants nothing.
/// </summary>
public static class FulfillmentRolePermissions
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<FulfillmentPermission>> Table =
        new Dictionary<string, IReadOnlySet<FulfillmentPermission>>(StringComparer.Ordinal)
        {
            ["MerchantOwner"] = new HashSet<FulfillmentPermission>
            {
                FulfillmentPermission.ViewFulfillments, FulfillmentPermission.ProcessFulfillments, FulfillmentPermission.ConfirmDelivery,
            },
            ["MerchantAdmin"] = new HashSet<FulfillmentPermission>
            {
                FulfillmentPermission.ViewFulfillments, FulfillmentPermission.ProcessFulfillments, FulfillmentPermission.ConfirmDelivery,
            },
            ["MerchantStaff"] = new HashSet<FulfillmentPermission>
            {
                FulfillmentPermission.ViewFulfillments, FulfillmentPermission.ProcessFulfillments,
            },
        };

    public static bool IsKnownRole(string? role) => role is not null && Table.ContainsKey(role);

    public static bool Grants(string? role, FulfillmentPermission permission) =>
        role is not null && Table.TryGetValue(role, out var permissions) && permissions.Contains(permission);
}

/// <summary>
/// Tenant &amp; Merchant's verdict for one subject in one tenant (ADR-025 section 1): an active membership and its role,
/// or nothing. The role is a string from Tenant &amp; Merchant's role set.
/// </summary>
public sealed record MembershipVerdict(bool Active, string? Role)
{
    public static readonly MembershipVerdict Inactive = new(false, null);
}

/// <summary>
/// Asks Tenant &amp; Merchant, the membership authority, for a verdict. Implementations never cache verdicts and throw
/// <see cref="MembershipUnavailableException"/> when no verdict can be obtained.
/// </summary>
public interface IMembershipVerifier
{
    Task<MembershipVerdict> VerifyAsync(Guid tenantId, string subjectId, string? correlationId, CancellationToken cancellationToken);
}

/// <summary>The authenticated merchant-portal user of a request: the token's subject and the request's correlation ID.</summary>
public sealed record MerchantCaller(string SubjectId, string CorrelationId);

/// <summary>
/// Tenant &amp; Merchant's membership verdict could not be obtained: no verification client is configured, the call
/// failed, timed out or answered something unexpected, or no service token was issued (ADR-025 section 2). The request
/// is refused without reading or writing anything, and the API answers <c>503</c>.
/// </summary>
public sealed class MembershipUnavailableException : Exception
{
    public MembershipUnavailableException()
    {
    }

    public MembershipUnavailableException(string message)
        : base(message)
    {
    }

    public MembershipUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The access decision for a merchant request.</summary>
public enum FulfillmentAccess
{
    Allowed,

    /// <summary>Not an active member, or no such tenant: answered exactly like a missing tenant (<c>404</c>).</summary>
    NotVisible,

    /// <summary>An active member whose role lacks the permission (<c>403</c>).</summary>
    Forbidden,
}

/// <summary>
/// Authorizes a merchant request against Tenant &amp; Merchant's verdict (ADR-014 rule 4, ADR-025 section 2, ADR-037
/// section 7). The tenant in the route is never proof: the caller's active membership and role are verified on every
/// request, and the verdict is never cached. Without a verdict, <see cref="MembershipUnavailableException"/> propagates
/// and nothing is read or written. Denials are logged as security events.
/// </summary>
public sealed partial class FulfillmentAccessAuthorizer(IMembershipVerifier verifier, ILogger<FulfillmentAccessAuthorizer> logger)
{
    public async Task<FulfillmentAccess> AuthorizeAsync(MerchantCaller caller, Guid tenantId, FulfillmentPermission permission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);

        MembershipVerdict verdict;
        try
        {
            verdict = await verifier.VerifyAsync(tenantId, caller.SubjectId, caller.CorrelationId, cancellationToken);
        }
        catch (MembershipUnavailableException)
        {
            FulfillmentMetrics.RecordMembershipCheck("unavailable");
            throw;
        }

        if (!verdict.Active)
        {
            FulfillmentMetrics.RecordMembershipCheck("not_visible");
            LogNotVisible(logger, caller.SubjectId, tenantId, permission);
            return FulfillmentAccess.NotVisible;
        }

        if (!FulfillmentRolePermissions.IsKnownRole(verdict.Role))
        {
            LogUnknownRole(logger, tenantId);
        }

        if (!FulfillmentRolePermissions.Grants(verdict.Role, permission))
        {
            FulfillmentMetrics.RecordMembershipCheck("forbidden");
            LogForbidden(logger, caller.SubjectId, tenantId, permission);
            return FulfillmentAccess.Forbidden;
        }

        FulfillmentMetrics.RecordMembershipCheck("allowed");
        return FulfillmentAccess.Allowed;
    }

    /// <summary>The command status of a denied access.</summary>
    public static CommandStatus StatusOf(FulfillmentAccess access) =>
        access == FulfillmentAccess.Forbidden ? CommandStatus.PermissionDenied : CommandStatus.TenantNotVisible;

    [LoggerMessage(
        EventId = 8010,
        Level = LogLevel.Warning,
        Message = "Fulfillment access denied: subject {Subject} has no active membership in tenant {TenantId} (permission {Permission})")]
    private static partial void LogNotVisible(ILogger logger, string subject, Guid tenantId, FulfillmentPermission permission);

    [LoggerMessage(
        EventId = 8011,
        Level = LogLevel.Warning,
        Message = "Fulfillment access denied: the role of subject {Subject} in tenant {TenantId} lacks permission {Permission}")]
    private static partial void LogForbidden(ILogger logger, string subject, Guid tenantId, FulfillmentPermission permission);

    // The role value itself is not logged: it is untrusted input of an open set, and could be arbitrarily long.
    [LoggerMessage(
        EventId = 8012,
        Level = LogLevel.Warning,
        Message = "Tenant & Merchant returned a role unknown to Fulfillment for tenant {TenantId}; it grants no permission")]
    private static partial void LogUnknownRole(ILogger logger, Guid tenantId);
}

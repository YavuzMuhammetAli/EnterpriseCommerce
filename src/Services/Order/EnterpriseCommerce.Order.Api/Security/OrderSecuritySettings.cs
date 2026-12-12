using EnterpriseCommerce.BuildingBlocks.Authentication;

namespace EnterpriseCommerce.Order.Api.Security;

/// <summary>
/// Access token validation (ADR-017 section 4): tokens are validated locally against Identity's published keys.
/// Configuration section <c>Order:Authentication</c>.
/// </summary>
internal sealed class OrderAuthenticationSettings
{
    public const string SectionName = "Order:Authentication";

    /// <summary>The storefront front end's audience (ADR-017 section 3): Order serves storefront customers (ADR-031 section 9).</summary>
    public const string DefaultUserAudience = "ec-storefront";

    /// <summary>The audience of service tokens issued for this service (the internal fulfillment snapshot, ADR-038 section 1).</summary>
    public const string DefaultServiceAudience = "order-api";

    /// <summary>Identity's public issuer URI, matched exactly against <c>iss</c>. Required.</summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// Optional internal address of Identity's OpenID Connect metadata. Defaults to the issuer's
    /// <c>.well-known/openid-configuration</c>. The issuer in tokens is still the public issuer.
    /// </summary>
    public string? MetadataAddress { get; set; }

    /// <summary>The audience of service tokens issued for this service.</summary>
    public string ServiceAudience { get; set; } = DefaultServiceAudience;

    /// <summary>The front-end audiences whose user tokens are customers. Defaults to the storefront.</summary>
    public string[]? UserAudiences { get; set; }

    public IReadOnlyList<string> EffectiveUserAudiences => UserAudiences is { Length: > 0 } audiences ? audiences : [DefaultUserAudience];

    public IEnumerable<string> Validate(bool isDevelopment)
    {
        if (!Uri.TryCreate(Issuer, UriKind.Absolute, out var issuer))
        {
            yield return $"{SectionName}:Issuer must be an absolute URI.";
        }
        else if (!isDevelopment && issuer.Scheme != Uri.UriSchemeHttps)
        {
            yield return $"{SectionName}:Issuer must use HTTPS outside Development.";
        }

        if (MetadataAddress is { Length: > 0 } && !Uri.TryCreate(MetadataAddress, UriKind.Absolute, out _))
        {
            yield return $"{SectionName}:MetadataAddress must be an absolute URI.";
        }

        if (string.IsNullOrWhiteSpace(ServiceAudience))
        {
            yield return $"{SectionName}:ServiceAudience is required.";
        }

        if (EffectiveUserAudiences.Any(audience => string.IsNullOrWhiteSpace(audience) || audience == ServiceAudience))
        {
            yield return $"{SectionName}:UserAudiences must not contain an empty audience, nor the service audience.";
        }
    }
}

/// <summary>
/// The internal fulfillment snapshot for Fulfillment (ADR-038 section 1, ORDER_API_CONTRACT.md section 8).
/// Configuration section <c>Order:FulfillmentSnapshots</c>.
/// </summary>
internal sealed class FulfillmentSnapshotSettings
{
    public const string SectionName = "Order:FulfillmentSnapshots";

    /// <summary>The scope a service token needs for the internal fulfillment snapshot.</summary>
    public const string Scope = "svc.order.fulfillment-snapshots";

    /// <summary>
    /// The <c>svc-</c> clients allowed to read fulfillment snapshots. Empty by default, which denies every caller:
    /// deployment configuration adds <c>svc-fulfillment</c>.
    /// </summary>
    public string[] AllowedClientIds { get; set; } = [];

    public IEnumerable<string> Validate()
    {
        foreach (var clientId in AllowedClientIds)
        {
            if (clientId is null
                || !clientId.StartsWith(CallerClaims.ServiceClientPrefix, StringComparison.Ordinal)
                || clientId.Length <= CallerClaims.ServiceClientPrefix.Length)
            {
                yield return $"{SectionName}:AllowedClientIds may contain only '{CallerClaims.ServiceClientPrefix}' service clients.";
            }
        }
    }
}

/// <summary>
/// The internal notification context for Notification (ADR-043 section 1, ORDER_API_CONTRACT.md section 8).
/// Configuration section <c>Order:NotificationContexts</c>.
/// </summary>
internal sealed class NotificationContextSettings
{
    public const string SectionName = "Order:NotificationContexts";

    /// <summary>The scope a service token needs for the internal notification context.</summary>
    public const string Scope = "svc.order.notification-context";

    /// <summary>
    /// The <c>svc-</c> clients allowed to read notification contexts. Empty by default, which denies every caller:
    /// deployment configuration adds <c>svc-notification</c>.
    /// </summary>
    public string[] AllowedClientIds { get; set; } = [];

    public IEnumerable<string> Validate()
    {
        foreach (var clientId in AllowedClientIds)
        {
            if (clientId is null
                || !clientId.StartsWith(CallerClaims.ServiceClientPrefix, StringComparison.Ordinal)
                || clientId.Length <= CallerClaims.ServiceClientPrefix.Length)
            {
                yield return $"{SectionName}:AllowedClientIds may contain only '{CallerClaims.ServiceClientPrefix}' service clients.";
            }
        }
    }
}

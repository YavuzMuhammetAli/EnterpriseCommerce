using EnterpriseCommerce.BuildingBlocks.Authentication;

namespace EnterpriseCommerce.Notification.Api.Security;

/// <summary>
/// Access token validation (ADR-017 section 4, NOTIFICATION_API_CONTRACT.md section 2.1): tokens are validated locally
/// against Identity's published keys, by three schemes with one audience group each. Configuration section
/// <c>Notification:Authentication</c>.
/// </summary>
internal sealed class NotificationAuthenticationSettings
{
    public const string SectionName = "Notification:Authentication";

    /// <summary>The merchant portal's audience: merchant users set their preferences.</summary>
    public const string DefaultMerchantAudience = "ec-merchant";

    /// <summary>The storefront front end's audience: a customer reads their history and sets their preferences.</summary>
    public const string DefaultCustomerAudience = "ec-storefront";

    /// <summary>The audience of service tokens that call Notification's internal endpoint (the security-email handover).</summary>
    public const string DefaultServiceAudience = "notification-api";

    /// <summary>Identity's public issuer URI, matched exactly against <c>iss</c>. Required.</summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// Optional internal address of Identity's OpenID Connect metadata. Defaults to the issuer's
    /// <c>.well-known/openid-configuration</c>. The issuer in tokens is still the public issuer.
    /// </summary>
    public string? MetadataAddress { get; set; }

    /// <summary>The audiences of the merchant scheme. Defaults to the merchant portal.</summary>
    public string[]? MerchantAudiences { get; set; }

    /// <summary>The audiences of the customer scheme. Defaults to the storefront.</summary>
    public string[]? CustomerAudiences { get; set; }

    /// <summary>The audience of the service scheme. Defaults to <c>notification-api</c>.</summary>
    public string? ServiceAudience { get; set; }

    public IReadOnlyList<string> EffectiveMerchantAudiences => MerchantAudiences is { Length: > 0 } audiences ? audiences : [DefaultMerchantAudience];

    public IReadOnlyList<string> EffectiveCustomerAudiences => CustomerAudiences is { Length: > 0 } audiences ? audiences : [DefaultCustomerAudience];

    public string EffectiveServiceAudience => string.IsNullOrWhiteSpace(ServiceAudience) ? DefaultServiceAudience : ServiceAudience;

    public IEnumerable<string> Validate(bool isDevelopment)
    {
        // A rooted path such as "/x" parses as an absolute file URI on Linux, so the scheme is checked as well.
        if (!Uri.TryCreate(Issuer, UriKind.Absolute, out var issuer) || (issuer.Scheme != Uri.UriSchemeHttps && issuer.Scheme != Uri.UriSchemeHttp))
        {
            yield return $"{SectionName}:Issuer must be an absolute http or https URI.";
        }
        else if (!isDevelopment && issuer.Scheme != Uri.UriSchemeHttps)
        {
            yield return $"{SectionName}:Issuer must use HTTPS outside Development.";
        }

        if (MetadataAddress is { Length: > 0 } && !Uri.TryCreate(MetadataAddress, UriKind.Absolute, out _))
        {
            yield return $"{SectionName}:MetadataAddress must be an absolute URI.";
        }

        if (EffectiveMerchantAudiences.Concat(EffectiveCustomerAudiences).Any(string.IsNullOrWhiteSpace))
        {
            yield return $"{SectionName}:MerchantAudiences and CustomerAudiences must contain non-empty values.";
        }

        // One audience in two groups would let one token reach both route groups: the separation is the point. A service
        // audience shared with a user audience would also let a user token call the internal endpoint's scheme.
        var distinct = EffectiveMerchantAudiences.Concat(EffectiveCustomerAudiences).Append(EffectiveServiceAudience).ToList();
        if (distinct.Count != distinct.Distinct(StringComparer.Ordinal).Count())
        {
            yield return $"{SectionName}:MerchantAudiences, CustomerAudiences and ServiceAudience must be distinct.";
        }
    }
}

/// <summary>
/// The internal security-email intake (ADR-042 section 1, NOTIFICATION_API_CONTRACT.md section 6). Configuration section
/// <c>Notification:SecurityEmails</c> (the origins and paths of the links are read by the Application settings).
/// </summary>
internal sealed class SecurityEmailCallerSettings
{
    public const string SectionName = "Notification:SecurityEmails";

    /// <summary>The scope a service token needs for the security-email handover.</summary>
    public const string Scope = "svc.notification.security-email";

    /// <summary>
    /// The <c>svc-</c> clients allowed to hand over security emails. Empty by default, which denies every caller: deployment
    /// configuration adds <c>svc-identity</c>.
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

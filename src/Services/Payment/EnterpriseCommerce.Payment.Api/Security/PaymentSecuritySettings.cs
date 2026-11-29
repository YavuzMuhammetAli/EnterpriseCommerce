using EnterpriseCommerce.BuildingBlocks.Authentication;

namespace EnterpriseCommerce.Payment.Api.Security;

/// <summary>
/// Access token validation (ADR-017 section 4): tokens are validated locally against Identity's published keys.
/// Configuration section <c>Payment:Authentication</c>.
/// </summary>
internal sealed class PaymentAuthenticationSettings
{
    public const string SectionName = "Payment:Authentication";
    public const string DefaultServiceAudience = "payment-api";

    /// <summary>The storefront front end's audience: a customer reads their own payments (ADR-034 section 2).</summary>
    public const string DefaultUserAudience = "ec-storefront";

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
            yield return $"{SectionName}:UserAudiences must be non-empty and distinct from the service audience.";
        }
    }
}

/// <summary>
/// The internal payment API for Order's checkout saga (ADR-034 section 2, PAYMENT_API_CONTRACT.md section 3).
/// Configuration section <c>Payment:Payments</c>.
/// </summary>
internal sealed class PaymentClientSettings
{
    public const string SectionName = "Payment:Payments";

    /// <summary>The scope a service token needs for the internal payment API.</summary>
    public const string Scope = "svc.payment.payments";

    /// <summary>
    /// The <c>svc-</c> clients allowed to create payments. Empty by default, which denies every caller: deployment
    /// configuration adds <c>svc-order</c>.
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

using EnterpriseCommerce.BuildingBlocks.Authentication;

namespace EnterpriseCommerce.Cart.Api.Security;

/// <summary>
/// Access token validation (ADR-017 section 4): tokens are validated locally against Identity's published keys.
/// Configuration section <c>Cart:Authentication</c>.
/// </summary>
internal sealed class CartAuthenticationSettings
{
    public const string SectionName = "Cart:Authentication";

    /// <summary>The storefront front end's audience (ADR-017 section 3): Cart serves storefront customers (ADR-029 section 1).</summary>
    public const string DefaultUserAudience = "ec-storefront";

    /// <summary>The audience of service tokens issued for this service: the internal checkout hand-off (ADR-032 section 4).</summary>
    public const string DefaultServiceAudience = "cart-api";

    /// <summary>Identity's public issuer URI, matched exactly against <c>iss</c>. Required.</summary>
    public string? Issuer { get; set; }

    /// <summary>
    /// Optional internal address of Identity's OpenID Connect metadata. Defaults to the issuer's
    /// <c>.well-known/openid-configuration</c>. The issuer in tokens is still the public issuer.
    /// </summary>
    public string? MetadataAddress { get; set; }

    /// <summary>The front-end audiences whose user tokens are customers. Defaults to the storefront.</summary>
    public string[]? UserAudiences { get; set; }

    /// <summary>The audience of service tokens for the internal checkout hand-off (ADR-032).</summary>
    public string ServiceAudience { get; set; } = DefaultServiceAudience;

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
            yield return $"{SectionName}:UserAudiences must not contain an empty audience or the service audience.";
        }
    }
}

/// <summary>
/// The internal checkout hand-off for Order (ADR-032, CART_API_CONTRACT.md section 11). Configuration section
/// <c>Cart:Checkout</c>.
/// </summary>
internal sealed class CheckoutClientSettings
{
    public const string SectionName = "Cart:Checkout";

    /// <summary>The scope a service token needs for the checkout hand-off.</summary>
    public const string Scope = "svc.cart.checkout";

    /// <summary>
    /// The <c>svc-</c> clients allowed to read checkout snapshots and complete checkouts. Empty by default, which denies
    /// every caller: Order's <c>svc-order</c> is added by deployment configuration only.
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

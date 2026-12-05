namespace EnterpriseCommerce.Fulfillment.Api.Security;

/// <summary>
/// Access token validation (ADR-017 section 4, ADR-037 section 7): tokens are validated locally against Identity's
/// published keys, by two schemes with one audience group each. Configuration section <c>Fulfillment:Authentication</c>.
/// </summary>
internal sealed class FulfillmentAuthenticationSettings
{
    public const string SectionName = "Fulfillment:Authentication";

    /// <summary>The merchant portal's audience: merchant members work fulfillments of their tenant.</summary>
    public const string DefaultMerchantAudience = "ec-merchant";

    /// <summary>The storefront front end's audience: a customer reads their own order's fulfillment.</summary>
    public const string DefaultCustomerAudience = "ec-storefront";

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

    public IReadOnlyList<string> EffectiveMerchantAudiences => MerchantAudiences is { Length: > 0 } audiences ? audiences : [DefaultMerchantAudience];

    public IReadOnlyList<string> EffectiveCustomerAudiences => CustomerAudiences is { Length: > 0 } audiences ? audiences : [DefaultCustomerAudience];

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

        // One audience in both groups would let one token reach both route groups: the separation is the point.
        if (EffectiveMerchantAudiences.Intersect(EffectiveCustomerAudiences, StringComparer.Ordinal).Any())
        {
            yield return $"{SectionName}:MerchantAudiences and CustomerAudiences must be distinct.";
        }
    }
}

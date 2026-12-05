namespace EnterpriseCommerce.Fulfillment.Infrastructure.ServiceClients;

/// <summary>
/// Fulfillment's own service client at Identity (<c>Fulfillment:ServiceClient</c>): the client credentials grant with
/// <c>private_key_jwt</c> (ADR-017, ADR-038 section 1). One client, one key, a token per scope: one for Order's fulfillment
/// snapshot and, with the API milestone, one for Tenant &amp; Merchant's membership verification. The private key is
/// read from a file outside the repository.
/// </summary>
internal sealed class ServiceClientOptions
{
    public const string SectionName = "Fulfillment:ServiceClient";

    /// <summary>Identity's token endpoint.</summary>
    public Uri? TokenEndpoint { get; set; }

    /// <summary>The audience of the client assertion: the Identity issuer. Defaults to <c>Fulfillment:Authentication:Issuer</c>.</summary>
    public Uri? Issuer { get; set; }

    public string ClientId { get; set; } = "svc-fulfillment";

    /// <summary>A PEM file with the client's RSA private key, from a protected store. Never committed.</summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>The <c>kid</c> of the key in the client's registered JWKS, if it has one.</summary>
    public string? KeyId { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Whether any value is set. A partial configuration is an error, not a disabled client.</summary>
    public bool IsSpecified => TokenEndpoint is not null || !string.IsNullOrWhiteSpace(PrivateKeyPath);

    public IEnumerable<string> Validate(bool isDevelopment)
    {
        if (!IsSpecified)
        {
            if (!isDevelopment)
            {
                yield return $"{SectionName} is required: Fulfillment calls Order and Tenant & Merchant as a service client.";
            }

            yield break;
        }

        foreach (var (name, value) in new[] { ("TokenEndpoint", TokenEndpoint), ("Issuer", Issuer) })
        {
            if (value is not { IsAbsoluteUri: true } || (!isDevelopment && value.Scheme != Uri.UriSchemeHttps))
            {
                yield return $"{SectionName}:{name} must be an absolute {(isDevelopment ? string.Empty : "https ")}URI.";
            }
        }

        if (!ClientId.StartsWith("svc-", StringComparison.Ordinal) || ClientId.Length == "svc-".Length)
        {
            yield return $"{SectionName}:ClientId must be a service client (svc- prefix).";
        }

        if (string.IsNullOrWhiteSpace(PrivateKeyPath))
        {
            yield return $"{SectionName}:PrivateKeyPath is required.";
        }

        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromSeconds(30))
        {
            yield return $"{SectionName}:Timeout must be between 0 and 30 seconds.";
        }
    }
}

/// <summary>The base address and bound of one internal API Fulfillment calls.</summary>
internal abstract class ServiceEndpointOptions
{
    /// <summary>The service's own internal base address (not the Gateway's), ending with <c>/</c>.</summary>
    public Uri? BaseAddress { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    protected abstract string SectionName { get; }

    /// <summary>Whether the endpoint is configured. Without it, the calls give no usable answer.</summary>
    public bool IsSpecified => BaseAddress is not null;

    public IEnumerable<string> Validate(bool isDevelopment, bool serviceClientSpecified)
    {
        if (BaseAddress is null)
        {
            if (!isDevelopment)
            {
                yield return $"{SectionName}:BaseAddress is required outside Development.";
            }

            yield break;
        }

        if (!BaseAddress.IsAbsoluteUri || (!isDevelopment && BaseAddress.Scheme != Uri.UriSchemeHttps) || !BaseAddress.AbsolutePath.EndsWith('/'))
        {
            yield return $"{SectionName}:BaseAddress must be an absolute URI ending with '/', using HTTPS outside Development.";
        }

        if (!serviceClientSpecified)
        {
            yield return $"{SectionName} needs {ServiceClientOptions.SectionName}: the call is authenticated with a service token.";
        }

        if (Timeout < TimeSpan.FromMilliseconds(100) || Timeout > TimeSpan.FromSeconds(30))
        {
            yield return $"{SectionName}:Timeout must be 100 milliseconds to 30 seconds.";
        }
    }
}

/// <summary>Order's internal fulfillment snapshot (ADR-038 section 1). Section <c>Fulfillment:OrderSnapshots</c>.</summary>
internal sealed class OrderSnapshotOptions : ServiceEndpointOptions
{
    public const string Section = "Fulfillment:OrderSnapshots";

    /// <summary>The scope of Order's fulfillment snapshot (ORDER_API_CONTRACT.md section 8).</summary>
    public const string Scope = "svc.order.fulfillment-snapshots";

    /// <summary>The largest snapshot answer accepted: 50 lines of the longest names fit well below it.</summary>
    public const int MaxResponseBytes = 256 * 1024;

    protected override string SectionName => Section;
}

/// <summary>Tenant &amp; Merchant's internal membership verification (ADR-025). Section <c>Fulfillment:MembershipVerification</c>.</summary>
internal sealed class MembershipVerificationOptions : ServiceEndpointOptions
{
    public const string Section = "Fulfillment:MembershipVerification";

    /// <summary>The scope of Tenant &amp; Merchant's verification API (TENANT_MERCHANT_API_CONTRACT.md section 3.3).</summary>
    public const string Scope = "svc.tenant-merchant.membership-verification";

    protected override string SectionName => Section;
}

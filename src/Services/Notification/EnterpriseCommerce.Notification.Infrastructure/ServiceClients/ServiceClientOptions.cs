namespace EnterpriseCommerce.Notification.Infrastructure.ServiceClients;

/// <summary>
/// Notification's own service client at Identity (<c>Notification:ServiceClient</c>): the client credentials grant with
/// <c>private_key_jwt</c> (ADR-017, ADR-043 section 4). One client, one key, a token per scope: one for Order's
/// notification context, one for Tenant &amp; Merchant's notification recipients and one for Identity's notification address.
/// The private key is read from a file outside the repository.
/// </summary>
internal sealed class ServiceClientOptions
{
    public const string SectionName = "Notification:ServiceClient";

    /// <summary>Identity's token endpoint.</summary>
    public Uri? TokenEndpoint { get; set; }

    /// <summary>The audience of the client assertion: the Identity issuer. Defaults to <c>Notification:Authentication:Issuer</c>.</summary>
    public Uri? Issuer { get; set; }

    public string ClientId { get; set; } = "svc-notification";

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
                yield return $"{SectionName} is required: Notification calls Order, Tenant & Merchant and Identity as a service client.";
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

        if (Timeout < TimeSpan.FromMilliseconds(100) || Timeout > TimeSpan.FromSeconds(30))
        {
            yield return $"{SectionName}:Timeout must be 100 milliseconds to 30 seconds.";
        }
    }
}

/// <summary>The base address and bound of one internal API Notification calls.</summary>
internal abstract class ServiceEndpointOptions
{
    /// <summary>The service's own internal base address (not the Gateway's), ending with <c>/</c>.</summary>
    public Uri? BaseAddress { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    protected abstract string SectionName { get; }

    /// <summary>Whether the endpoint is configured. Without it, the calls give no usable answer.</summary>
    public bool IsSpecified => BaseAddress is not null;

    /// <summary>
    /// The errors of the endpoint. Outside Development the address is required (HTTPS, with a trailing slash). In Development
    /// a missing address, or an address without a service client, leaves the endpoint unconfigured: the refusing adapter stays
    /// and every delivery that needs it is deferred.
    /// </summary>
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

        if (!serviceClientSpecified && !isDevelopment)
        {
            yield return $"{SectionName} needs {ServiceClientOptions.SectionName}: the call is authenticated with a service token.";
        }

        if (Timeout < TimeSpan.FromMilliseconds(100) || Timeout > TimeSpan.FromSeconds(30))
        {
            yield return $"{SectionName}:Timeout must be 100 milliseconds to 30 seconds.";
        }
    }
}

/// <summary>Order's internal notification context (ADR-043 section 1). Section <c>Notification:OrderContexts</c>.</summary>
internal sealed class OrderContextOptions : ServiceEndpointOptions
{
    public const string Section = "Notification:OrderContexts";

    /// <summary>The scope of Order's notification context (ORDER_API_CONTRACT.md section 8).</summary>
    public const string Scope = "svc.order.notification-context";

    /// <summary>The largest answer accepted: the body is a handful of short members.</summary>
    public const int MaxResponseBytes = 16 * 1024;

    protected override string SectionName => Section;
}

/// <summary>Tenant &amp; Merchant's internal notification recipients (ADR-043 section 3). Section <c>Notification:MerchantRecipients</c>.</summary>
internal sealed class MerchantRecipientsOptions : ServiceEndpointOptions
{
    public const string Section = "Notification:MerchantRecipients";

    /// <summary>The scope of Tenant &amp; Merchant's recipients API (TENANT_MERCHANT_API_CONTRACT.md section 3.4).</summary>
    public const string Scope = "svc.tenant-merchant.notification-recipients";

    /// <summary>The largest answer accepted: a tenant's Owners and Admins, a small set, fit well below it.</summary>
    public const int MaxResponseBytes = 256 * 1024;

    protected override string SectionName => Section;
}

/// <summary>Identity's internal notification address (ADR-043 section 2). Section <c>Notification:RecipientAddresses</c>.</summary>
internal sealed class RecipientAddressOptions : ServiceEndpointOptions
{
    public const string Section = "Notification:RecipientAddresses";

    /// <summary>The scope of Identity's notification address API.</summary>
    public const string Scope = "svc.identity.notification-recipients";

    /// <summary>The largest answer accepted: a verdict and one address.</summary>
    public const int MaxResponseBytes = 8 * 1024;

    protected override string SectionName => Section;
}

namespace EnterpriseCommerce.Order.Infrastructure.ServiceClients;

/// <summary>
/// Order's own service client at Identity (<c>Order:ServiceClient</c>): the client credentials grant with
/// <c>private_key_jwt</c> (ADR-017, ADR-031 section 9). One client, one key, a token per scope: one for Cart's checkout
/// hand-off and one for Inventory's reservations. The private key is read from a file outside the repository.
/// </summary>
internal sealed class ServiceClientOptions
{
    public const string SectionName = "Order:ServiceClient";

    /// <summary>Identity's token endpoint.</summary>
    public Uri? TokenEndpoint { get; set; }

    /// <summary>The audience of the client assertion: the Identity issuer. Defaults to <c>Order:Authentication:Issuer</c>.</summary>
    public Uri? Issuer { get; set; }

    public string ClientId { get; set; } = "svc-order";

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
                yield return $"{SectionName} is required: Order calls Cart, Inventory and Payment as a service client.";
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

/// <summary>The base address and bound of one service Order calls.</summary>
internal abstract class ServiceEndpointOptions
{
    /// <summary>The service's own internal base address (not the Gateway's), ending with <c>/</c>.</summary>
    public Uri? BaseAddress { get; set; }

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);

    protected abstract string SectionName { get; }

    /// <summary>Whether the service needs Order's service client (Catalog's public read does not).</summary>
    protected virtual bool NeedsServiceClient => true;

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

        if (NeedsServiceClient && !serviceClientSpecified)
        {
            yield return $"{SectionName} needs {ServiceClientOptions.SectionName}: the call is authenticated with a service token.";
        }

        if (Timeout < TimeSpan.FromMilliseconds(100) || Timeout > TimeSpan.FromSeconds(30))
        {
            yield return $"{SectionName}:Timeout must be 100 milliseconds to 30 seconds.";
        }
    }
}

/// <summary>Cart's internal checkout hand-off (ADR-032). Section <c>Order:Cart</c>.</summary>
internal sealed class CartEndpointOptions : ServiceEndpointOptions
{
    public const string Section = "Order:Cart";

    /// <summary>The scope of Cart's checkout hand-off (CART_API_CONTRACT.md section 11).</summary>
    public const string Scope = "svc.cart.checkout";

    protected override string SectionName => Section;
}

/// <summary>Inventory's internal reservations (INVENTORY_API_CONTRACT.md section 7). Section <c>Order:Inventory</c>.</summary>
internal sealed class InventoryEndpointOptions : ServiceEndpointOptions
{
    public const string Section = "Order:Inventory";

    /// <summary>The scope of Inventory's reservation API.</summary>
    public const string Scope = "svc.inventory.reservations";

    protected override string SectionName => Section;
}

/// <summary>Payment's internal payment creation (PAYMENT_API_CONTRACT.md section 3, ADR-035). Section <c>Order:Payment</c>.</summary>
internal sealed class PaymentEndpointOptions : ServiceEndpointOptions
{
    public const string Section = "Order:Payment";

    /// <summary>The scope of Payment's internal payment API.</summary>
    public const string Scope = "svc.payment.payments";

    protected override string SectionName => Section;
}

/// <summary>Catalog's anonymous public product read (ADR-031 section 5). Section <c>Order:Catalog</c>.</summary>
internal sealed class CatalogEndpointOptions : ServiceEndpointOptions
{
    public const string Section = "Order:Catalog";

    public CatalogEndpointOptions() => Timeout = TimeSpan.FromSeconds(3);

    /// <summary>The largest product answer accepted. 64 KiB to 8 MiB.</summary>
    public int MaxResponseBytes { get; set; } = 1024 * 1024;

    protected override string SectionName => Section;

    protected override bool NeedsServiceClient => false;
}

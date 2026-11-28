namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>One option of a variant, for example size M.</summary>
public sealed record VariantOption(string Key, string Value);

/// <summary>
/// What an order line copies from Catalog's public product read at checkout (ADR-031 section 5): the product and
/// variant identity, the SKU, the names and options to show, the first image and the authoritative unit price. The
/// bounds mirror Catalog's and Cart's, so every published product fits.
/// </summary>
public sealed record ProductSnapshot
{
    public const int MaxNameLength = 200;
    public const int MaxSkuLength = 64;
    public const int MaxOptions = 10;
    public const int MaxOptionKeyLength = 40;
    public const int MaxOptionValueLength = 100;
    public const int MaxImageUrlLength = 2048;
    public const int MaxImageAltTextLength = 250;

    private ProductSnapshot(
        Guid productId,
        Guid variantId,
        string sku,
        string name,
        IReadOnlyList<VariantOption> options,
        string? imageUrl,
        string? imageAltText,
        decimal unitPrice,
        string currency)
    {
        ProductId = productId;
        VariantId = variantId;
        Sku = sku;
        Name = name;
        Options = options;
        ImageUrl = imageUrl;
        ImageAltText = imageAltText;
        UnitPrice = unitPrice;
        Currency = currency;
    }

    public Guid ProductId { get; }

    public Guid VariantId { get; }

    public string Sku { get; }

    public string Name { get; }

    public IReadOnlyList<VariantOption> Options { get; }

    public string? ImageUrl { get; }

    public string? ImageAltText { get; }

    public decimal UnitPrice { get; }

    public string Currency { get; }

    /// <summary>Creates a snapshot, or returns <c>null</c> when a value breaks a bound (a Catalog answer Order cannot store).</summary>
    public static ProductSnapshot? TryCreate(
        Guid productId,
        Guid variantId,
        string? sku,
        string? name,
        IReadOnlyList<VariantOption>? options,
        string? imageUrl,
        string? imageAltText,
        decimal unitPrice,
        string? currency)
    {
        options ??= [];
        var valid = productId != Guid.Empty
            && variantId != Guid.Empty
            && IsText(sku, MaxSkuLength)
            && IsText(name, MaxNameLength)
            && options.Count <= MaxOptions
            && options.All(option => option is not null && IsText(option.Key, MaxOptionKeyLength) && IsText(option.Value, MaxOptionValueLength))
            && (imageUrl is null || IsHttpsUrl(imageUrl))
            && (imageAltText is null || imageAltText.Length <= MaxImageAltTextLength)
            && OrderMoney.IsValidUnitPrice(unitPrice)
            && OrderMoney.IsSupportedCurrency(currency);

        return valid
            ? new ProductSnapshot(productId, variantId, sku!, name!, [.. options], imageUrl, imageUrl is null ? null : imageAltText, unitPrice, currency!)
            : null;
    }

    private static bool IsText(string? value, int maxLength) =>
        value is { Length: > 0 } && value.Length <= maxLength && !string.IsNullOrWhiteSpace(value);

    private static bool IsHttpsUrl(string value) =>
        value.Length <= MaxImageUrlLength && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}

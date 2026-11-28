using System.Net;
using System.Text.Json;
using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Orders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Order.Infrastructure.ServiceClients;

/// <summary>
/// Reads <c>GET /api/v1/catalog/products/{productId}</c>, Catalog's anonymous public read (CATALOG_API_CONTRACT.md
/// section 2.2), and maps it strictly (ADR-031 section 5). It is the same read Cart uses, pinned for Order by
/// <c>OrderConsumerContractTests</c> in Catalog's tests.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A <c>200</c> must be the documented shape for exactly that product, or the whole answer is refused.</item>
/// <item>Only a <c>404</c> whose problem type is Catalog's <c>product-not-found</c> means "not published"; any other
/// <c>404</c> looks like a routing error and fails closed.</item>
/// <item>Everything else, a timeout included, raises <see cref="CatalogUnavailableException"/>. There is no retry: the
/// customer's next checkout is the retry.</item>
/// <item>The caller's cancellation passes through as cancellation, never as an outage.</item>
/// </list>
/// Logs carry the failure kind and status only: no product, customer or body.
/// </remarks>
internal sealed partial class CatalogProductReader(HttpClient httpClient, IOptions<CatalogEndpointOptions> options, ILogger<CatalogProductReader> logger)
    : ICatalogProductReader
{
    public const string ProductNotFoundType = "https://errors.enterprisecommerce.example/catalog/product-not-found";
    private const string CorrelationHeader = "X-Correlation-ID";

    public async Task<CatalogProduct?> ReadAsync(Guid productId, string? correlationId, CancellationToken cancellationToken)
    {
        var started = OrderMetrics.Start();
        if (options.Value.BaseAddress is not { } baseAddress)
        {
            throw Unavailable("NotConfigured", 0, started);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseAddress, $"api/v1/catalog/products/{productId:D}"));
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(correlationId))
        {
            request.Headers.TryAddWithoutValidation(CorrelationHeader, correlationId);
        }

        HttpResponseMessage response;
        string body;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or TimeoutException or IOException)
        {
            throw Unavailable(exception is TaskCanceledException or TimeoutException ? "Timeout" : "NotReached", 0, started, exception);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound && IsProductNotFound(response, body))
            {
                OrderMetrics.RecordDependency("catalog", "read_product", "not_published", OrderMetrics.Since(started));
                return null;
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw Unavailable("UnexpectedStatus", (int)response.StatusCode, started);
            }

            var product = Map(productId, body) ?? throw Unavailable("Malformed", 200, started);
            OrderMetrics.RecordDependency("catalog", "read_product", "found", OrderMetrics.Since(started));
            return product;
        }
    }

    private static bool IsProductNotFound(HttpResponseMessage response, string body)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/problem+json")
        {
            return false;
        }

        try
        {
            using var problem = JsonDocument.Parse(body);
            return problem.RootElement.ValueKind == JsonValueKind.Object
                && problem.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() == ProductNotFoundType;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The product, or <c>null</c> when the body is not the documented shape for <paramref name="productId"/>. Values the
    /// order cannot store (a price with more decimals, an unsupported currency) are kept as they are: the checkout
    /// refuses the line as unavailable instead of rounding or guessing.
    /// </summary>
    internal static CatalogProduct? Map(Guid productId, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !Json.TryGuid(root, "id", out var id) || id != productId
                || !Json.TryGuid(root, "tenantId", out var tenantId)
                || !Json.TryString(root, "name", out var name)
                || !root.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Array
                || !root.TryGetProperty("media", out var media) || media.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? imageUrl = null;
            string? imageAltText = null;
            if (media.GetArrayLength() > 0)
            {
                var first = media[0];
                if (first.ValueKind != JsonValueKind.Object || !Json.TryString(first, "url", out var url) || !Json.TryOptionalString(first, "altText", out imageAltText))
                {
                    return null;
                }

                imageUrl = url;
            }

            var active = new Dictionary<Guid, CatalogVariant>();
            foreach (var variant in variants.EnumerateArray())
            {
                if (variant.ValueKind != JsonValueKind.Object
                    || !Json.TryGuid(variant, "id", out var variantId)
                    || !Json.TryString(variant, "sku", out var sku)
                    || !variant.TryGetProperty("isActive", out var isActive) || isActive.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    || !TryOptions(variant, out var variantOptions)
                    || !variant.TryGetProperty("price", out var price) || price.ValueKind != JsonValueKind.Object
                    || !price.TryGetProperty("amount", out var amount) || amount.ValueKind != JsonValueKind.Number || !amount.TryGetDecimal(out var unitPrice)
                    || !Json.TryString(price, "currency", out var currency))
                {
                    return null;
                }

                if (isActive.GetBoolean() && !active.TryAdd(variantId, new CatalogVariant(variantId, sku, variantOptions, unitPrice, currency)))
                {
                    return null;
                }
            }

            return new CatalogProduct(productId, tenantId, name, imageUrl, imageAltText, active);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryOptions(JsonElement variant, out List<VariantOption> options)
    {
        options = [];
        if (!variant.TryGetProperty("options", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var option in array.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object || !Json.TryString(option, "key", out var key) || !Json.TryString(option, "value", out var value))
            {
                return false;
            }

            options.Add(new VariantOption(key, value));
        }

        return true;
    }

    private CatalogUnavailableException Unavailable(string failure, int statusCode, long started, Exception? exception = null)
    {
        OrderMetrics.RecordDependency("catalog", "read_product", "failed", OrderMetrics.Since(started));
        LogUnavailable(logger, failure, statusCode, exception?.GetType().Name ?? string.Empty);
        return exception is null
            ? new CatalogUnavailableException($"Catalog gave no usable answer: {failure}.")
            : new CatalogUnavailableException($"Catalog gave no usable answer: {failure}.", exception);
    }

    [LoggerMessage(
        EventId = 5130,
        Level = LogLevel.Warning,
        Message = "No usable product answer from Catalog ({Failure}, HTTP {StatusCode}, {ExceptionType}); the checkout fails closed")]
    private static partial void LogUnavailable(ILogger logger, string failure, int statusCode, string exceptionType);
}

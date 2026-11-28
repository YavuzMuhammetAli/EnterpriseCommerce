using System.Text.Json;
using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Checkout;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Order.Infrastructure.ServiceClients;

/// <summary>
/// Cart's internal checkout hand-off (CART_API_CONTRACT.md section 11, ADR-032). The customer is in the body. A
/// snapshot answer is mapped strictly: anything but the documented shapes is <see cref="CartSnapshotStatus.Unavailable"/>.
/// </summary>
internal sealed partial class CartCheckoutClient(
    HttpClient httpClient,
    OrderServiceTokenProvider tokens,
    IOptions<ServiceClientOptions> client,
    IOptions<CartEndpointOptions> endpoint,
    ILogger<CartCheckoutClient> logger) : ICartCheckoutClient
{
    public const string VersionMismatchType = "https://errors.enterprisecommerce.example/cart/cart-version-mismatch";
    public const string CartEmptyType = "https://errors.enterprisecommerce.example/cart/cart-empty";

    public async Task<CartSnapshotResult> GetSnapshotAsync(string customerSubject, int cartVersion, string correlationId, CancellationToken cancellationToken)
    {
        var started = OrderMetrics.Start();
        using var response = await SendAsync("internal/v1/cart/checkout-snapshots", new { customerSubject, cartVersion }, correlationId, cancellationToken);
        var result = response switch
        {
            { Failure: CallFailure.None, Status: 200 } when Map(response.Body) is { } snapshot && snapshot.Version == cartVersion => new CartSnapshotResult(CartSnapshotStatus.Snapshot, snapshot, snapshot.Version),
            { Failure: CallFailure.None, Status: 409 } when response.ProblemType == VersionMismatchType => new CartSnapshotResult(CartSnapshotStatus.VersionMismatch, CurrentVersion: CurrentVersion(response.Body)),
            { Failure: CallFailure.None, Status: 422 } when response.ProblemType == CartEmptyType => new CartSnapshotResult(CartSnapshotStatus.Empty),
            _ => Unavailable(response),
        };
        OrderMetrics.RecordDependency("cart", "checkout_snapshot", result.Status.ToString().ToLowerInvariant(), OrderMetrics.Since(started));
        return result;
    }

    public async Task<CartCompletionOutcome> CompleteAsync(string customerSubject, Guid cartId, int cartVersion, string correlationId, CancellationToken cancellationToken)
    {
        var started = OrderMetrics.Start();
        using var response = await SendAsync("internal/v1/cart/checkout-completions", new { customerSubject, cartId, cartVersion }, correlationId, cancellationToken);
        var answered = response is { Failure: CallFailure.None, Status: 200 }
            && response.Body?.RootElement is { ValueKind: JsonValueKind.Object } root
            && root.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.String;
        if (!answered)
        {
            LogFailed(logger, "checkout_completion", response.Failure.ToString(), response.Status);
        }

        OrderMetrics.RecordDependency("cart", "checkout_completion", answered ? "answered" : "failed", OrderMetrics.Since(started));
        return answered ? CartCompletionOutcome.Answered : CartCompletionOutcome.Failed;
    }

    /// <summary>The cart, or <c>null</c> when the body is not the documented shape of a cart with lines.</summary>
    internal static CartSnapshot? Map(JsonDocument? body)
    {
        if (body?.RootElement is not { ValueKind: JsonValueKind.Object } root
            || !Json.TryGuid(root, "id", out var cartId)
            || !Json.TryInt(root, "version", out var version)
            || !Json.TryGuid(root, "merchantTenantId", out var merchant)
            || !Json.TryString(root, "currency", out var currency)
            || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
        {
            return null;
        }

        var lines = new List<CartSnapshotLine>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !Json.TryGuid(item, "id", out var itemId)
                || !Json.TryGuid(item, "productId", out var productId)
                || !Json.TryGuid(item, "variantId", out var variantId)
                || !Json.TryInt(item, "quantity", out var quantity)
                || !item.TryGetProperty("unitPrice", out var price) || price.ValueKind != JsonValueKind.Object
                || !price.TryGetProperty("amount", out var amount) || amount.ValueKind != JsonValueKind.Number || !amount.TryGetDecimal(out var unitPrice)
                || !Json.TryString(price, "currency", out var lineCurrency)
                || !Json.TryString(item, "availability", out var availability))
            {
                return null;
            }

            lines.Add(new CartSnapshotLine(itemId, productId, variantId, quantity, unitPrice, lineCurrency, availability == "available"));
        }

        return new CartSnapshot(cartId, version, merchant, currency, lines);
    }

    private static int CurrentVersion(JsonDocument? body) =>
        body?.RootElement is { ValueKind: JsonValueKind.Object } root && Json.TryInt(root, "currentVersion", out var current) ? current : 0;

    private Task<ServiceResponse> SendAsync(string path, object body, string correlationId, CancellationToken cancellationToken) =>
        ServiceHttpCaller.SendAsync(httpClient, tokens, CartEndpointOptions.Scope, endpoint.Value.BaseAddress, client.Value.IsSpecified, HttpMethod.Post, path, body, null, correlationId, cancellationToken);

    private CartSnapshotResult Unavailable(ServiceResponse response)
    {
        LogFailed(logger, "checkout_snapshot", response.Failure.ToString(), response.Status);
        return new CartSnapshotResult(CartSnapshotStatus.Unavailable);
    }

    [LoggerMessage(EventId = 5110, Level = LogLevel.Warning, Message = "No usable answer from Cart for {Operation} ({Failure}, HTTP {StatusCode})")]
    private static partial void LogFailed(ILogger logger, string operation, string failure, int statusCode);
}

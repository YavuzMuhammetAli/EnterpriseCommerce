using System.Globalization;
using System.Text.Json;
using EnterpriseCommerce.Fulfillment.Application.Intakes;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.ServiceClients;

/// <summary>
/// Calls <c>GET /internal/v1/orders/{orderId}/fulfillment-snapshot</c> at Order (ADR-038 sections 1 and 3) and
/// classifies every answer. It never throws for a remote failure.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>200</c>: a snapshot, parsed leniently. A body that is not the documented shape is returned as a snapshot
/// that fails validation (the intake is then rejected), because it is a contract violation and not a retry case.</item>
/// <item><c>404 order-not-found</c> and <c>409 order-not-confirmed</c>, recognized by their problem <c>type</c>: the
/// order is not (yet) fetchable, which Order's contract rules out for a confirmed order. Rejected.</item>
/// <item>Everything else: no usable answer, retried with backoff: Order unreachable, a timeout, no service token,
/// <c>401</c>, <c>403</c>, <c>5xx</c>, another <c>404</c> (a wrong base address, not an order) or <c>409</c>.</item>
/// </list>
/// It never logs the body, the customer subject or a token.
/// </remarks>
internal sealed partial class OrderSnapshotClient(
    HttpClient httpClient,
    FulfillmentServiceTokenProvider tokens,
    IOptions<OrderSnapshotOptions> options,
    IOptions<ServiceClientOptions> serviceClient,
    ILogger<OrderSnapshotClient> logger) : IOrderSnapshotClient
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/order/";

    public async Task<SnapshotAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken)
    {
        using var result = await InternalApiCaller.GetAsync(
            httpClient, tokens, OrderSnapshotOptions.Scope, options.Value.BaseAddress, serviceClient.Value.IsSpecified,
            $"internal/v1/orders/{orderId:D}/fulfillment-snapshot", correlationId, cancellationToken);

        if (result.Failure == InternalCallFailure.None)
        {
            return new SnapshotAnswer(SnapshotAnswerKind.Found, Parse(result.Body!.RootElement));
        }

        if (result.StatusCode == 404 && result.ProblemType == TypeBase + "order-not-found")
        {
            return new SnapshotAnswer(SnapshotAnswerKind.NotFound);
        }

        if (result.StatusCode == 409 && result.ProblemType == TypeBase + "order-not-confirmed")
        {
            return new SnapshotAnswer(SnapshotAnswerKind.NotConfirmed);
        }

        LogUnavailable(logger, orderId, result.Failure.ToString(), result.StatusCode ?? 0, result.Exception?.GetType().Name ?? string.Empty);
        return new SnapshotAnswer(SnapshotAnswerKind.Unavailable);
    }

    /// <summary>The snapshot as Order stated it. A value of the wrong shape makes the whole snapshot invalid, never a guess.</summary>
    internal static OrderSnapshotData Parse(JsonElement root)
    {
        var invalid = new OrderSnapshotData(Guid.Empty, Guid.Empty, null, null, null, default, null);
        if (root.ValueKind != JsonValueKind.Object
            || !TryGuid(root, "orderId", out var orderId)
            || !TryGuid(root, "tenantId", out var tenantId)
            || !TryText(root, "orderNumber", out var orderNumber)
            || !TryText(root, "customerSubject", out var customerSubject)
            || !TryText(root, "currency", out var currency)
            || !root.TryGetProperty("confirmedAtUtc", out var confirmed)
            || confirmed.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(confirmed.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var confirmedAt)
            || !root.TryGetProperty("lines", out var lines)
            || lines.ValueKind != JsonValueKind.Array)
        {
            return invalid;
        }

        var parsed = new List<SnapshotLine>();
        foreach (var line in lines.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Object
                || !TryInt(line, "lineNumber", out var lineNumber)
                || !TryGuid(line, "productId", out var productId)
                || !TryGuid(line, "variantId", out var variantId)
                || !TryText(line, "sku", out var sku)
                || !TryText(line, "name", out var name)
                || !TryInt(line, "quantity", out var quantity)
                || !line.TryGetProperty("options", out var options)
                || options.ValueKind != JsonValueKind.Array)
            {
                return invalid;
            }

            var lineOptions = new List<LineOption>();
            foreach (var option in options.EnumerateArray())
            {
                if (option.ValueKind != JsonValueKind.Object || !TryText(option, "key", out var key) || !TryText(option, "value", out var value))
                {
                    return invalid;
                }

                lineOptions.Add(new LineOption(key, value));
            }

            parsed.Add(new SnapshotLine(lineNumber, productId, variantId, sku, name, lineOptions, quantity));
        }

        return new OrderSnapshotData(orderId, tenantId, orderNumber, customerSubject, currency, confirmedAt, parsed);
    }

    private static bool TryGuid(JsonElement element, string name, out Guid value)
    {
        value = Guid.Empty;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String && property.TryGetGuid(out value);
    }

    private static bool TryText(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return true;
    }

    private static bool TryInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value);
    }

    [LoggerMessage(
        EventId = 8060,
        Level = LogLevel.Warning,
        Message = "No usable fulfillment snapshot of order {OrderId} from Order ({Failure}, HTTP {StatusCode}, {ExceptionType}); the intake is retried with backoff")]
    private static partial void LogUnavailable(ILogger logger, Guid orderId, string failure, int statusCode, string exceptionType);
}

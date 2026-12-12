using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseCommerce.Notification.Application.Delivery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.Infrastructure.ServiceClients;

/// <summary>
/// Calls <c>GET /internal/v1/orders/{orderId}/notification-context</c> at Order (ADR-043 sections 1 and 4) and classifies
/// every answer. It never throws for a remote failure and never logs the body, the customer subject or a token.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>200</c> with the documented shape: <see cref="ResolutionKind.Found" />.</item>
/// <item><c>200</c> that is not the documented shape (a missing or mistyped member, an unreadable or oversized body, another
/// order than asked): <see cref="ResolutionKind.Found" /> with <b>no</b> context, which the delivery processor reads as a
/// contract violation (<c>RequiresIntervention</c>, <c>recipient-contract-violation</c>). It is not retried.</item>
/// <item><c>404 order-not-found</c>, recognized by the problem <c>type</c>: <see cref="ResolutionKind.NotFound" />.</item>
/// <item>Everything else: <see cref="ResolutionKind.Unavailable" />, a deferral that consumes no send attempt: Order
/// unreachable, a timeout, no service token, <c>401</c> after a renewed token, <c>403</c>, <c>5xx</c>, another <c>404</c> (a
/// wrong base address, not an order) or <c>409</c>.</item>
/// </list>
/// </remarks>
internal sealed partial class OrderNotificationContextClient(
    HttpClient httpClient,
    NotificationServiceTokenProvider tokens,
    IOptions<OrderContextOptions> options,
    IOptions<ServiceClientOptions> serviceClient,
    ILogger<OrderNotificationContextClient> logger) : IOrderNotificationContextClient
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/order/";

    public async Task<OrderContextAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken)
    {
        using var result = await InternalApiCaller.GetAsync(
            httpClient, tokens, OrderContextOptions.Scope, options.Value.BaseAddress, serviceClient.Value.IsSpecified,
            $"internal/v1/orders/{orderId:D}/notification-context", OrderContextOptions.MaxResponseBytes, correlationId, cancellationToken);

        if (result.Failure == InternalCallFailure.None)
        {
            if (Parse(result.Body!.RootElement) is { } context && context.OrderId == orderId)
            {
                return OrderContextAnswer.Found(context);
            }

            LogContractViolation(logger, orderId);
            return new OrderContextAnswer(ResolutionKind.Found, null);
        }

        if (result.Failure == InternalCallFailure.MalformedBody && result.StatusCode == 200)
        {
            LogContractViolation(logger, orderId);
            return new OrderContextAnswer(ResolutionKind.Found, null);
        }

        if (result.StatusCode == 404 && result.ProblemType == TypeBase + "order-not-found")
        {
            return OrderContextAnswer.NotFound;
        }

        LogUnavailable(logger, orderId, result.Failure.ToString(), result.StatusCode ?? 0, result.Exception?.GetType().Name ?? string.Empty);
        return OrderContextAnswer.Unavailable;
    }

    /// <summary>The context as Order stated it, or <c>null</c> when any member is missing, of the wrong type or out of its bounds.</summary>
    internal static OrderNotificationContext? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !TryGuid(root, "orderId", out var orderId)
            || !TryGuid(root, "tenantId", out var tenantId)
            || !TryText(root, "orderNumber", out var orderNumber) || !OrderNumber().IsMatch(orderNumber)
            || !TryText(root, "customerSubject", out var customerSubject) || !IsSubject(customerSubject)
            || !TryText(root, "status", out var status) || !Token().IsMatch(status)
            || !TryText(root, "currency", out var currency) || !Currency().IsMatch(currency)
            || !root.TryGetProperty("total", out var total) || total.ValueKind != JsonValueKind.Number || !total.TryGetDecimal(out var amount) || amount < 0 || decimal.Round(amount, 2) != amount
            || !root.TryGetProperty("lineCount", out var lineCount) || lineCount.ValueKind != JsonValueKind.Number || !lineCount.TryGetInt32(out var lines) || lines < 0)
        {
            return null;
        }

        return new OrderNotificationContext(orderId, tenantId, orderNumber, customerSubject, status, currency, amount, lines);
    }

    private static bool IsSubject(string value) => value.Length is > 0 and <= 128 && !value.Any(char.IsControl) && !string.IsNullOrWhiteSpace(value);

    private static bool TryGuid(JsonElement element, string name, out Guid value)
    {
        value = Guid.Empty;
        return element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(property.GetString(), "D", out value)
            && value != Guid.Empty;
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

    [GeneratedRegex("^EC-[0-9]{10}$", RegexOptions.CultureInvariant)]
    private static partial Regex OrderNumber();

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex("^[A-Z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex Currency();

    [LoggerMessage(
        EventId = 10130,
        Level = LogLevel.Warning,
        Message = "No usable notification context of order {OrderId} from Order ({Failure}, HTTP {StatusCode}, {ExceptionType}); the delivery is deferred")]
    private static partial void LogUnavailable(ILogger logger, Guid orderId, string failure, int statusCode, string exceptionType);

    [LoggerMessage(
        EventId = 10131,
        Level = LogLevel.Error,
        Message = "Order answered the notification context of order {OrderId} with a body that breaks its contract; the notification needs an operator")]
    private static partial void LogContractViolation(ILogger logger, Guid orderId);
}

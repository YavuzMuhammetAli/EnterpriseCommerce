using System.Text.Json.Serialization;
using EnterpriseCommerce.Order.Application.Orders;

namespace EnterpriseCommerce.Order.Api.Orders;

/// <summary>
/// <c>POST /api/v1/orders</c> (ORDER_API_CONTRACT.md section 3). It names the reviewed cart version only: no member
/// names a customer, merchant, price, total, reservation or status.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CheckoutRequest(int? CartVersion);

/// <summary>
/// <c>POST /api/v1/orders/{orderId}/payment</c> (ORDER_API_CONTRACT.md section 6a): a synthetic payment method token
/// only. No member names an amount, a status or a payment result, and card data is never accepted.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PaymentRequestBody(string? PaymentMethod);

internal sealed record OrderPaymentResponse(Guid? PaymentId, DateTimeOffset RequestedAt, DateTimeOffset PayBy);

internal sealed record MoneyResponse(decimal Amount, string Currency);

internal sealed record OptionResponse(string Key, string Value);

internal sealed record ImageResponse(string Url, string? AltText);

internal sealed record OrderLineResponse(
    Guid Id,
    Guid ProductId,
    Guid VariantId,
    string Name,
    string Sku,
    IReadOnlyList<OptionResponse> Options,
    ImageResponse? Image,
    int Quantity,
    MoneyResponse UnitPrice,
    MoneyResponse LineTotal);

internal sealed record OrderHistoryResponse(string Status, string? Reason, DateTimeOffset At);

/// <summary>An order, as its customer reads it (section 5). Nothing internal (saga, reservation) is in it.</summary>
internal sealed record OrderResponse(
    Guid Id,
    string OrderNumber,
    int Version,
    string Status,
    string? FailureReason,
    string? ClosedReason,
    Guid MerchantTenantId,
    string Currency,
    IReadOnlyList<OrderLineResponse> Lines,
    int LineCount,
    MoneyResponse Subtotal,
    MoneyResponse Total,
    DateTimeOffset? PaymentDueAt,
    OrderPaymentResponse? Payment,
    IReadOnlyList<OrderHistoryResponse> History,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static OrderResponse From(OrderView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new OrderResponse(
            view.Id,
            view.OrderNumber,
            view.Version,
            view.Status.ToString(),
            view.FailureReason?.ToString(),
            view.ClosedReason?.ToString(),
            view.MerchantTenantId,
            view.Currency,
            [.. view.Lines.Select(line => new OrderLineResponse(
                line.Id,
                line.ProductId,
                line.VariantId,
                line.Name,
                line.Sku,
                [.. line.Options.Select(option => new OptionResponse(option.Key, option.Value))],
                line.ImageUrl is null ? null : new ImageResponse(line.ImageUrl, line.ImageAltText),
                line.Quantity,
                new MoneyResponse(line.UnitPrice, line.Currency),
                new MoneyResponse(line.LineTotal, line.Currency)))],
            view.Lines.Count,
            new MoneyResponse(view.Subtotal, view.Currency),
            new MoneyResponse(view.Total, view.Currency),
            view.PaymentDueAt,
            view.Payment is { } payment ? new OrderPaymentResponse(payment.PaymentId, payment.RequestedAt, payment.PayBy) : null,
            [.. view.History.Select(change => new OrderHistoryResponse(change.Status.ToString(), change.Reason, change.At))],
            view.CreatedAt,
            view.UpdatedAt);
    }
}

/// <summary>An order in the customer's list (section 4).</summary>
internal sealed record OrderSummaryResponse(
    Guid Id,
    string OrderNumber,
    string Status,
    Guid MerchantTenantId,
    MoneyResponse Total,
    int LineCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

internal sealed record OrderPageResponse(IReadOnlyList<OrderSummaryResponse> Items, int Page, int PageSize, long TotalCount);

internal sealed record FulfillmentSnapshotLineResponse(
    int LineNumber,
    Guid ProductId,
    Guid VariantId,
    string Sku,
    string Name,
    IReadOnlyList<OptionResponse> Options,
    int Quantity);

/// <summary>
/// The internal fulfillment snapshot (ORDER_API_CONTRACT.md section 8, ADR-038 section 1): no price, total, payment or
/// reservation. It carries the customer subject, which no event may.
/// </summary>
internal sealed record FulfillmentSnapshotResponse(
    Guid OrderId,
    Guid TenantId,
    string OrderNumber,
    string CustomerSubject,
    string Currency,
    DateTimeOffset ConfirmedAtUtc,
    int OrderVersion,
    IReadOnlyList<FulfillmentSnapshotLineResponse> Lines)
{
    public static FulfillmentSnapshotResponse From(FulfillmentSnapshotView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new FulfillmentSnapshotResponse(
            view.OrderId,
            view.TenantId,
            view.OrderNumber,
            view.CustomerSubject,
            view.Currency,
            view.ConfirmedAt.ToUniversalTime(),
            view.OrderVersion,
            [.. view.Lines.Select(line => new FulfillmentSnapshotLineResponse(
                line.LineNumber,
                line.ProductId,
                line.VariantId,
                line.Sku,
                line.Name,
                [.. line.Options.Select(option => new OptionResponse(option.Key, option.Value))],
                line.Quantity))]);
    }
}

/// <summary>
/// The internal notification context (ORDER_API_CONTRACT.md section 8, ADR-043 section 1): no line, price per line,
/// payment, reservation or idempotency data. It carries the customer subject, which no event may.
/// </summary>
internal sealed record NotificationContextResponse(
    Guid OrderId,
    Guid TenantId,
    string OrderNumber,
    string CustomerSubject,
    string Status,
    string Currency,
    decimal Total,
    int LineCount)
{
    public static NotificationContextResponse From(NotificationContextView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new NotificationContextResponse(
            view.OrderId, view.TenantId, view.OrderNumber, view.CustomerSubject, view.Status.ToString(), view.Currency, view.Total, view.LineCount);
    }
}

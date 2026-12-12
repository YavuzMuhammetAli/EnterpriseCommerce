using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.Application.Orders;

/// <summary>One line of an order, as a customer reads it.</summary>
public sealed record OrderLineView(
    Guid Id,
    Guid ProductId,
    Guid VariantId,
    string Name,
    string Sku,
    IReadOnlyList<VariantOption> Options,
    string? ImageUrl,
    string? ImageAltText,
    int Quantity,
    decimal UnitPrice,
    decimal LineTotal,
    string Currency);

/// <summary>One entry of the status history.</summary>
public sealed record OrderHistoryView(OrderStatus Status, string? Reason, DateTimeOffset At);

/// <summary>The customer's payment request: its payment (once Payment created it) and its deadline. Nothing internal.</summary>
public sealed record OrderPaymentView(Guid? PaymentId, DateTimeOffset RequestedAt, DateTimeOffset PayBy);

/// <summary>An order with its lines and history, as its customer reads it. Nothing internal (saga, reservation) is in it.</summary>
public sealed record OrderView(
    Guid Id,
    string OrderNumber,
    int Version,
    OrderStatus Status,
    CheckoutFailureReason? FailureReason,
    OrderClosedReason? ClosedReason,
    Guid MerchantTenantId,
    string Currency,
    IReadOnlyList<OrderLineView> Lines,
    decimal Subtotal,
    decimal Total,
    DateTimeOffset? PaymentDueAt,
    OrderPaymentView? Payment,
    IReadOnlyList<OrderHistoryView> History,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static OrderView Of(CustomerOrder order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return new OrderView(
            order.Id,
            order.OrderNumber,
            order.Version,
            order.Status,
            order.FailureReason,
            order.ClosedReason,
            order.MerchantTenantId,
            order.Currency,
            [.. order.Lines.OrderBy(line => line.LineNumber).Select(line => new OrderLineView(
                line.Id, line.ProductId, line.VariantId, line.Name, line.Sku, line.Options, line.ImageUrl, line.ImageAltText,
                line.Quantity, line.UnitPrice, line.LineTotal, line.Currency))],
            order.Subtotal,
            order.Total,
            order.PaymentDueAt,
            order.Payment is { } payment ? new OrderPaymentView(payment.PaymentId, payment.RequestedAt, payment.PayBy) : null,
            [.. order.History.OrderBy(change => change.OrderVersion).Select(change => new OrderHistoryView(change.Status, change.Reason, change.At))],
            order.CreatedAt,
            order.UpdatedAt);
    }
}

/// <summary>An order in the customer's list.</summary>
public sealed record OrderSummaryView(
    Guid Id,
    string OrderNumber,
    OrderStatus Status,
    Guid MerchantTenantId,
    decimal Total,
    string Currency,
    int LineCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The order an idempotency key created, with the fingerprint of the request that created it.</summary>
public sealed record IdempotentCheckout(OrderView Order, byte[] RequestFingerprint);

/// <summary>One line of the fulfillment snapshot: what Fulfillment packs, with no price (ADR-038 section 1).</summary>
public sealed record FulfillmentSnapshotLine(
    int LineNumber,
    Guid ProductId,
    Guid VariantId,
    string Sku,
    string Name,
    IReadOnlyList<VariantOption> Options,
    int Quantity);

/// <summary>
/// A confirmed order as Fulfillment reads it (ADR-038 section 1): the merchant, the customer subject and the lines,
/// and no price, payment or reservation.
/// </summary>
public sealed record FulfillmentSnapshotView(
    Guid OrderId,
    Guid TenantId,
    string OrderNumber,
    string CustomerSubject,
    string Currency,
    DateTimeOffset ConfirmedAt,
    int OrderVersion,
    IReadOnlyList<FulfillmentSnapshotLine> Lines);

/// <summary>What the snapshot read found.</summary>
public enum FulfillmentSnapshotOutcome
{
    Found,
    NotFound,

    /// <summary>The order exists in another status: only <c>Confirmed</c> has a snapshot.</summary>
    NotConfirmed,
}

/// <summary>The answer of the snapshot read: the snapshot only when the order is <c>Confirmed</c>.</summary>
public sealed record FulfillmentSnapshotResult(FulfillmentSnapshotOutcome Outcome, FulfillmentSnapshotView? Snapshot);

/// <summary>
/// What Notification needs about an order, in any status (ADR-043 section 1): no lines, no price per line, no payment, no
/// reservation and no idempotency data. It carries the customer subject, which no event may.
/// </summary>
public sealed record NotificationContextView(
    Guid OrderId,
    Guid TenantId,
    string OrderNumber,
    string CustomerSubject,
    OrderStatus Status,
    string Currency,
    decimal Total,
    int LineCount);

/// <summary>The customer's reads. Every read is scoped by the customer subject: another customer's order is never found.</summary>
public interface IOrderQueries
{
    Task<OrderView?> GetAsync(string customerSubject, Guid orderId, CancellationToken cancellationToken);

    /// <summary>The customer's order created with the key, or <c>null</c> (ADR-031 section 3, step 1).</summary>
    Task<IdempotentCheckout?> FindByIdempotencyKeyAsync(string customerSubject, string idempotencyKey, CancellationToken cancellationToken);

    Task<Page<OrderSummaryView>> ListAsync(string customerSubject, PageRequest page, CancellationToken cancellationToken);

    /// <summary>
    /// The fulfillment snapshot of an order, for the allow-listed service caller (ADR-038 section 1). Unlike the
    /// customer's reads, it is not scoped by a subject: the caller is a service, authorized by its client.
    /// </summary>
    Task<FulfillmentSnapshotResult> GetFulfillmentSnapshotAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>
    /// The notification context of an order in any status, or <c>null</c> (ADR-043 section 1). Like the snapshot it is not
    /// scoped by a subject: the caller is an allow-listed service.
    /// </summary>
    Task<NotificationContextView?> GetNotificationContextAsync(Guid orderId, CancellationToken cancellationToken);
}

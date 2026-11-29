using EnterpriseCommerce.Order.Domain.Common;

namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>Every line of the order is reserved until <paramref name="PaymentDueAt"/>; the order waits for payment.</summary>
public sealed record OrderAwaitingPayment(
    Guid OrderId,
    Guid MerchantTenantId,
    string OrderNumber,
    decimal Total,
    string Currency,
    int LineCount,
    DateTimeOffset PaymentDueAt,
    int OrderVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

/// <summary>The customer cancelled the order while it awaited payment.</summary>
public sealed record OrderCancelled(
    Guid OrderId,
    Guid MerchantTenantId,
    string OrderNumber,
    OrderClosedReason Reason,
    int OrderVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

/// <summary>The checkout completed: a matching payment succeeded and the reservation is committed (ADR-035 section 5).</summary>
public sealed record OrderConfirmed(
    Guid OrderId,
    Guid MerchantTenantId,
    string OrderNumber,
    decimal Total,
    string Currency,
    Guid PaymentId,
    int OrderVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

/// <summary>The order's payment window ended, or its reservation expired, before a payment result.</summary>
public sealed record OrderExpired(
    Guid OrderId,
    Guid MerchantTenantId,
    string OrderNumber,
    OrderClosedReason Reason,
    int OrderVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

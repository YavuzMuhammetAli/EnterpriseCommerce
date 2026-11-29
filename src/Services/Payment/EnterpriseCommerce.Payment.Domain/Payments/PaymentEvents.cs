using EnterpriseCommerce.Payment.Domain.Common;

namespace EnterpriseCommerce.Payment.Domain.Payments;

/// <summary>The payment's charge succeeded: the amount is collected.</summary>
public sealed record PaymentSucceeded(
    Guid PaymentId,
    Guid TenantId,
    Guid OrderId,
    string OrderNumber,
    decimal Amount,
    string Currency,
    int PaymentVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

/// <summary>The payment ended without a charge.</summary>
public sealed record PaymentFailed(
    Guid PaymentId,
    Guid TenantId,
    Guid OrderId,
    string OrderNumber,
    PaymentFailureReason Reason,
    int PaymentVersion,
    DateTimeOffset OccurredAt) : IDomainEvent;

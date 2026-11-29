using EnterpriseCommerce.Payment.Domain.Payments;

namespace EnterpriseCommerce.Payment.Application.Payments;

/// <summary>One public status change of a payment (PAYMENT_API_CONTRACT.md section 4).</summary>
public sealed record PaymentHistoryView(int Version, string Status, string? Reason, DateTimeOffset At);

/// <summary>The refund of a payment, once one was required.</summary>
public sealed record RefundView(string Status, DateTimeOffset RequestedAt);

/// <summary>A payment as its owner (the customer) or its creating client sees it: no provider internals, ever.</summary>
public sealed record PaymentView(
    Guid Id,
    Guid OrderId,
    Guid TenantId,
    string OrderNumber,
    int Version,
    PaymentStatus Status,
    string PublicStatus,
    PaymentFailureReason? FailureReason,
    decimal Amount,
    string Currency,
    DateTimeOffset PayBy,
    RefundView? Refund,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<PaymentHistoryView> History)
{
    /// <summary>
    /// The public status (an open set): the internal statuses a customer cannot act on are folded together, and a payment
    /// that requires intervention shows what it is waiting for, never why.
    /// </summary>
    public static string PublicStatusOf(PaymentStatus status, PaymentStatus? resumeStatus) => status switch
    {
        PaymentStatus.Initiated or PaymentStatus.Processing or PaymentStatus.Unresolved => "Processing",
        PaymentStatus.Succeeded => "Succeeded",
        PaymentStatus.Failed => "Failed",
        PaymentStatus.RefundPending => "RefundPending",
        PaymentStatus.Refunded => "Refunded",
        PaymentStatus.RequiresIntervention => resumeStatus == PaymentStatus.RefundPending ? "RefundPending" : "Processing",
        _ => "Processing",
    };

    public static PaymentView From(OrderPayment payment)
    {
        ArgumentNullException.ThrowIfNull(payment);
        var history = new List<PaymentHistoryView>();
        foreach (var record in payment.History.OrderBy(record => record.Version))
        {
            // The public history: changes of the public status only, with public reasons only. An intervention shows
            // the status it interrupted.
            var status = record.ToStatus == PaymentStatus.RequiresIntervention
                ? PublicStatusOf(record.FromStatus ?? PaymentStatus.Unresolved, null)
                : PublicStatusOf(record.ToStatus, null);
            if (history.Count > 0 && history[^1].Status == status)
            {
                continue;
            }

            history.Add(new PaymentHistoryView(record.Version, status, record.ToStatus == PaymentStatus.Failed ? record.Reason : null, record.At));
        }

        var firstRefund = payment.Operations.Where(operation => operation.Kind == OperationKind.Refund).MinBy(operation => operation.Sequence);
        var refund = firstRefund is null ? null : new RefundView(payment.Status == PaymentStatus.Refunded ? "Refunded" : "Pending", firstRefund.CreatedAt);
        return new PaymentView(
            payment.Id,
            payment.OrderId,
            payment.TenantId,
            payment.OrderNumber,
            payment.Version,
            payment.Status,
            PublicStatusOf(payment.Status, payment.ResumeStatus),
            payment.FailureReason,
            payment.Amount,
            payment.Currency,
            payment.PayBy,
            refund,
            payment.CreatedAt,
            payment.UpdatedAt,
            history);
    }
}

/// <summary>The reads of payments (ADR-009: plain queries, no mediator).</summary>
public interface IPaymentQueries
{
    /// <summary>The customer's own payment, or <c>null</c> for an unknown payment or another customer's.</summary>
    Task<PaymentView?> GetForCustomerAsync(string customerSubject, Guid paymentId, CancellationToken cancellationToken);

    /// <summary>The client's own payment, or <c>null</c>.</summary>
    Task<PaymentView?> GetForClientAsync(string clientId, Guid paymentId, CancellationToken cancellationToken);

    /// <summary>The client's payment created with the key, with its request fingerprint, or <c>null</c>.</summary>
    Task<(PaymentView View, byte[] Fingerprint)?> FindByIdempotencyKeyAsync(string clientId, string idempotencyKey, CancellationToken cancellationToken);
}

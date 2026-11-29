using System.Text.Json.Serialization;
using EnterpriseCommerce.Payment.Application.Payments;

namespace EnterpriseCommerce.Payment.Api.Payments;

/// <summary>An exact amount and its currency.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MoneyBody(decimal? Amount, string? Currency);

/// <summary><c>POST /internal/v1/payments</c> body (PAYMENT_API_CONTRACT.md section 3). No member names a status or a result.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CreatePaymentRequest(
    Guid? OrderId,
    Guid? TenantId,
    string? OrderNumber,
    string? CustomerSubject,
    MoneyBody? Amount,
    DateTimeOffset? PayBy,
    string? PaymentMethod);

internal sealed record MoneyResponse(decimal Amount, string Currency);

internal sealed record RefundResponse(string Status, DateTimeOffset RequestedAt);

internal sealed record HistoryResponse(int Version, string Status, string? Reason, DateTimeOffset At);

/// <summary>A payment as the creating client or the customer sees it (PAYMENT_API_CONTRACT.md section 4).</summary>
internal sealed record PaymentResponse(
    Guid Id,
    Guid OrderId,
    string OrderNumber,
    int Version,
    string Status,
    string? FailureReason,
    MoneyResponse Amount,
    RefundResponse? Refund,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<HistoryResponse>? History)
{
    public static PaymentResponse From(PaymentView view, bool withHistory)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new PaymentResponse(
            view.Id,
            view.OrderId,
            view.OrderNumber,
            view.Version,
            view.PublicStatus,
            view.FailureReason?.ToString(),
            new MoneyResponse(view.Amount, view.Currency),
            view.Refund is { } refund ? new RefundResponse(refund.Status, refund.RequestedAt) : null,
            view.CreatedAt,
            view.UpdatedAt,
            withHistory ? [.. view.History.Select(change => new HistoryResponse(change.Version, change.Status, change.Reason, change.At))] : null);
    }
}

using EnterpriseCommerce.Payment.Domain.Payments;

namespace EnterpriseCommerce.Payment.Application.Providers;

/// <summary>One charge, sent under its stable idempotency key (ADR-034 section 4).</summary>
/// <param name="IdempotencyKey"><c>charge-{paymentId}</c>.</param>
/// <param name="Amount">The exact amount Order stated.</param>
/// <param name="Currency">Its currency.</param>
/// <param name="PaymentMethod">The synthetic payment method token; never card data.</param>
/// <param name="Reference">A non-sensitive reference for the provider's records: the order number.</param>
public sealed record ChargeRequest(string IdempotencyKey, decimal Amount, string Currency, string PaymentMethod, string Reference);

/// <summary>One refund attempt of a succeeded charge, sent under its own stable idempotency key.</summary>
/// <param name="IdempotencyKey"><c>refund-{paymentId}-{n}</c>.</param>
/// <param name="ChargeIdempotencyKey">The charge's key, by which the provider knows the charge.</param>
/// <param name="ChargeReference">The provider's reference of the succeeded charge.</param>
/// <param name="Amount">The full charged amount: Phase 8 has no partial refunds.</param>
/// <param name="Currency">Its currency.</param>
public sealed record RefundRequest(string IdempotencyKey, string ChargeIdempotencyKey, string ChargeReference, decimal Amount, string Currency);

/// <summary>
/// The payment provider port (ADR-034 section 4). An adapter maps its provider's protocol to <see cref="ProviderAnswer"/>
/// and <b>never throws for a remote failure</b>: a timeout or a lost answer is <see cref="ProviderAnswer.Unknown"/>, and
/// a refusal to process is <see cref="ProviderAnswer.Unavailable"/>. It must never create a second operation for a key
/// it already knows, and it never logs payment method tokens or provider secrets.
/// </summary>
public interface IPaymentProvider
{
    /// <summary>A bounded name for logs and metrics, for example <c>simulated</c>.</summary>
    string Name { get; }

    Task<ProviderAnswer> ChargeAsync(ChargeRequest request, CancellationToken cancellationToken);

    /// <summary>The charge known under the key, or <see cref="ProviderAnswer.NotFound"/>.</summary>
    Task<ProviderAnswer> GetChargeAsync(string idempotencyKey, CancellationToken cancellationToken);

    Task<ProviderAnswer> RefundAsync(RefundRequest request, CancellationToken cancellationToken);

    /// <summary>The refund known under the key, or <see cref="ProviderAnswer.NotFound"/>.</summary>
    Task<ProviderAnswer> GetRefundAsync(string idempotencyKey, CancellationToken cancellationToken);
}

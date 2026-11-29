using EnterpriseCommerce.Payment.Application.Payments;
using EnterpriseCommerce.Payment.Domain.Payments;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Payment.Infrastructure.Persistence;

/// <summary>The read side (ADR-009): no-tracking reads, each scoped to its owner. A database failure answers <c>503</c>.</summary>
internal sealed class PaymentQueries(PaymentDbContext context) : IPaymentQueries
{
    public Task<PaymentView?> GetForCustomerAsync(string customerSubject, Guid paymentId, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("payment-read", async () =>
            await Detailed().SingleOrDefaultAsync(payment => payment.Id == paymentId && payment.CustomerSubject == customerSubject, cancellationToken) is { } payment
                ? PaymentView.From(payment)
                : null);

    public Task<PaymentView?> GetForClientAsync(string clientId, Guid paymentId, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync("payment-read-internal", async () =>
            await Detailed().SingleOrDefaultAsync(payment => payment.Id == paymentId && payment.ClientId == clientId, cancellationToken) is { } payment
                ? PaymentView.From(payment)
                : null);

    public Task<(PaymentView View, byte[] Fingerprint)?> FindByIdempotencyKeyAsync(string clientId, string idempotencyKey, CancellationToken cancellationToken) =>
        SqlServerErrors.GuardAsync<(PaymentView, byte[])?>("payment-idempotency", async () =>
            await Detailed().SingleOrDefaultAsync(payment => payment.ClientId == clientId && payment.IdempotencyKey == idempotencyKey, cancellationToken) is { } payment
                ? (PaymentView.From(payment), payment.RequestFingerprint)
                : null);

    private IQueryable<OrderPayment> Detailed() =>
        context.Payments.AsNoTracking()
            .Include(payment => payment.Operations)
            .Include(payment => payment.History)
            .AsSplitQuery();
}

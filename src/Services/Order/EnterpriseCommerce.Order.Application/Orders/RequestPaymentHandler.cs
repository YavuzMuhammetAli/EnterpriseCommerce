using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Orders;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Order.Application.Orders;

public enum RequestPaymentStatus
{
    /// <summary>Requested now, or already with the same method (<c>202</c>).</summary>
    Requested,

    /// <summary>The method is not a synthetic token (<c>400</c>).</summary>
    Invalid,

    /// <summary>No such order of the caller (<c>404</c>).</summary>
    NotFound,

    /// <summary>The order does not await payment (<c>409 order-not-payable</c>).</summary>
    NotPayable,

    /// <summary>A payment was requested with another method (<c>409 payment-already-requested</c>).</summary>
    DifferentMethod,

    /// <summary><c>payBy</c> passed (<c>409 payment-window-elapsed</c>).</summary>
    WindowElapsed,
}

public sealed record RequestPaymentResult(RequestPaymentStatus Status, OrderView? Order = null, OrderStatus? CurrentStatus = null);

/// <summary>
/// The customer's payment request (ADR-035 section 2): one transaction records it on the order and moves the saga to
/// <c>RequestingPayment</c>, leased to the request, which then runs the step inline: Payment is asked to charge the
/// order's own total before <c>payBy</c>. The order is the idempotency scope: a repeat with the same method answers the
/// order in its current state. The customer never confirms an order; the result arrives as Payment's event.
/// </summary>
public sealed partial class RequestPaymentHandler(
    IOrderWriteGate gate,
    IOrderQueries queries,
    ICheckoutStepRunner steps,
    CheckoutSettings settings,
    ILogger<RequestPaymentHandler> logger)
{
    /// <summary>The lease of the inline step: longer than the Payment call it covers.</summary>
    public static readonly TimeSpan InlineLease = TimeSpan.FromSeconds(60);

    public async Task<RequestPaymentResult> RequestAsync(string customerSubject, Guid orderId, string? paymentMethod, string correlationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(customerSubject);
        ArgumentException.ThrowIfNullOrEmpty(correlationId);
        if (!OrderPaymentRequest.IsValidPaymentMethod(paymentMethod))
        {
            OrderMetrics.RecordPaymentRequest("invalid");
            return new RequestPaymentResult(RequestPaymentStatus.Invalid);
        }

        var leaseOwner = $"request:{Guid.NewGuid():N}";
        var (status, current, leased) = await gate.ExecuteAsync("request-payment", async (session, token) =>
        {
            // Another customer's order is not found, exactly like an unknown one.
            if (await session.LockAsync(orderId, token) is not { } locked || locked.Order.CustomerSubject != customerSubject)
            {
                return WriteDecision.Rollback<(RequestPaymentStatus, OrderStatus?, bool)>((RequestPaymentStatus.NotFound, null, false));
            }

            var outcome = locked.Saga.RequestPayment(locked.Order, paymentMethod!, settings.PaymentSubmissionMargin, session.Now, leaseOwner, session.Now + InlineLease);
            var result = outcome switch
            {
                PaymentRequestOutcome.Requested or PaymentRequestOutcome.AlreadyRequested => RequestPaymentStatus.Requested,
                PaymentRequestOutcome.DifferentMethod => RequestPaymentStatus.DifferentMethod,
                PaymentRequestOutcome.WindowElapsed => RequestPaymentStatus.WindowElapsed,
                _ => RequestPaymentStatus.NotPayable,
            };
            return outcome == PaymentRequestOutcome.Requested
                ? WriteDecision.Commit<(RequestPaymentStatus, OrderStatus?, bool)>((result, locked.Order.Status, locked.Saga.IsLeasedBy(leaseOwner)))
                : WriteDecision.Rollback<(RequestPaymentStatus, OrderStatus?, bool)>((result, locked.Order.Status, false));
        }, cancellationToken);

        OrderMetrics.RecordPaymentRequest(status.ToString().ToLowerInvariant());
        if (status == RequestPaymentStatus.NotFound)
        {
            return new RequestPaymentResult(status);
        }

        if (leased)
        {
            LogRequested(logger, orderId, correlationId);

            // The create at Payment inline; the worker takes over after the lease if it is cut off.
            await steps.RunAsync(orderId, leaseOwner, cancellationToken);
        }

        return new RequestPaymentResult(status, await queries.GetAsync(customerSubject, orderId, CancellationToken.None), current);
    }

    [LoggerMessage(EventId = 5105, Level = LogLevel.Information, Message = "Payment of order {OrderId} requested (correlation {CorrelationId})")]
    private static partial void LogRequested(ILogger logger, Guid orderId, string correlationId);
}

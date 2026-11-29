using System.Text.RegularExpressions;

namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>What Order knows of the order's payment, as Payment's answers and events told it (never the authority).</summary>
public enum OrderPaymentState
{
    /// <summary>Requested; Payment has not answered the create yet.</summary>
    Requested,

    /// <summary>Payment accepted the create: the payment ID is known.</summary>
    Accepted,

    /// <summary>A matching <c>PaymentSucceeded</c> was accepted: the reservation is being committed.</summary>
    Succeeded,

    /// <summary>A <c>PaymentFailed</c> ended the order.</summary>
    Failed,
}

/// <summary>
/// The customer's payment request of an order (ADR-035 section 2): the synthetic method token, the deadline sent to
/// Payment, and the payment Payment created. Persisted before the first call, so that every retry sends the identical
/// request under the key <c>order-{orderId}</c>. One per order: the order is the idempotency scope.
/// </summary>
public sealed partial class OrderPaymentRequest
{
    public const int MaxPaymentMethodLength = 64;

    private OrderPaymentRequest(Guid orderId, string paymentMethod, DateTimeOffset payBy, DateTimeOffset now)
    {
        OrderId = orderId;
        PaymentMethod = paymentMethod;
        IdempotencyKey = OrderReservation.KeyFor(orderId);
        PayBy = payBy;
        RequestedAt = now;
        UpdatedAt = now;
        State = OrderPaymentState.Requested;
    }

    /// <summary>For the persistence layer only.</summary>
    private OrderPaymentRequest()
    {
        PaymentMethod = string.Empty;
        IdempotencyKey = string.Empty;
    }

    public Guid OrderId { get; private set; }

    /// <summary>The synthetic payment method token: never card data (ADR-034 section 4).</summary>
    public string PaymentMethod { get; private set; }

    /// <summary><c>order-{orderId}</c>: Payment's idempotency key for the create.</summary>
    public string IdempotencyKey { get; private set; }

    /// <summary>No charge is sent at or after it: the payment deadline minus the submission margin.</summary>
    public DateTimeOffset PayBy { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    /// <summary>The payment Payment created, once it answered or its first event arrived.</summary>
    public Guid? PaymentId { get; private set; }

    public OrderPaymentState State { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A synthetic payment method token: 1 to 64 of <c>a-z 0-9 -</c>.</summary>
    public static bool IsValidPaymentMethod(string? method) => method is not null && PaymentMethodPattern().IsMatch(method);

    internal static OrderPaymentRequest Create(Guid orderId, string paymentMethod, DateTimeOffset payBy, DateTimeOffset now) =>
        new(orderId, paymentMethod, payBy, now);

    /// <summary>Records the payment's ID; <c>false</c> when another payment is already recorded.</summary>
    internal bool RecordPayment(Guid paymentId, DateTimeOffset now)
    {
        if (PaymentId is { } known)
        {
            return known == paymentId;
        }

        PaymentId = paymentId;
        if (State == OrderPaymentState.Requested)
        {
            State = OrderPaymentState.Accepted;
        }

        UpdatedAt = now;
        return true;
    }

    internal void Succeed(DateTimeOffset now)
    {
        State = OrderPaymentState.Succeeded;
        UpdatedAt = now;
    }

    internal void Fail(DateTimeOffset now)
    {
        State = OrderPaymentState.Failed;
        UpdatedAt = now;
    }

    [GeneratedRegex("^[a-z0-9-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex PaymentMethodPattern();
}

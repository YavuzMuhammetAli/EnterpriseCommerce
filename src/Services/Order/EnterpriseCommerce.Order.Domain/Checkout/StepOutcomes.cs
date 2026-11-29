using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.Domain.Checkout;

/// <summary>
/// Why a remote step gave no definitive answer: a bounded, loggable category. A transient failure is retried with
/// backoff; a defect (a contract violation that a retry cannot fix) stops the saga for an operator (ADR-031 section 6).
/// </summary>
/// <param name="Category">A short kebab-case token, for example <c>timeout</c> or <c>idempotency-key-reused</c>.</param>
/// <param name="IsDefect">Whether retrying cannot help.</param>
public sealed record StepFailure(string Category, bool IsDefect)
{
    public static StepFailure Transient(string category) => new(category, false);

    public static StepFailure Defect(string category) => new(category, true);
}

/// <summary>The outcome of one create-reservation request (always the identical, persisted request).</summary>
public abstract record ReservationOutcome
{
    private ReservationOutcome()
    {
    }

    /// <summary>Inventory answered with the reservation (<c>201</c>, or <c>200</c> in its current state on a replay).</summary>
    public sealed record Obtained(ReservationRecord Reservation) : ReservationOutcome;

    /// <summary>Inventory refused: nothing was reserved (all or nothing).</summary>
    public sealed record Refused(CheckoutFailureReason Reason) : ReservationOutcome;

    /// <summary>No definitive answer.</summary>
    public sealed record Failed(StepFailure Failure) : ReservationOutcome;
}

/// <summary>The outcome of one release request of the recorded reservation.</summary>
public abstract record ReleaseOutcome
{
    private ReleaseOutcome()
    {
    }

    /// <summary>Inventory answered <c>200</c>: the reservation is released or expired (the answer's status).</summary>
    public sealed record Ended(ReservationState Status, long Version) : ReleaseOutcome;

    /// <summary>No definitive answer, or an answer the saga cannot accept.</summary>
    public sealed record Failed(StepFailure Failure) : ReleaseOutcome;
}

/// <summary>The outcome of one commit request of the recorded reservation (ADR-035 section 3).</summary>
public abstract record CommitOutcome
{
    private CommitOutcome()
    {
    }

    /// <summary>Inventory answered <c>200</c>: the reservation is committed (now, or already).</summary>
    public sealed record Committed(long Version) : CommitOutcome;

    /// <summary>Inventory refused definitively: the reservation ended first (<c>409 reservation-expired</c> or <c>-released</c>).</summary>
    public sealed record Ended(ReservationState Status) : CommitOutcome;

    /// <summary>No definitive answer, or an answer the saga cannot accept.</summary>
    public sealed record Failed(StepFailure Failure) : CommitOutcome;
}

/// <summary>Why Payment refused to create the order's payment: definitive, nothing was created.</summary>
public enum PaymentRefusal
{
    /// <summary><c>409 payment-window-elapsed</c>: <c>payBy</c> passed on Payment's clock.</summary>
    WindowElapsed,

    /// <summary><c>409 order-closed</c>: Payment learned the order's closure first.</summary>
    OrderClosed,
}

/// <summary>The outcome of one create-payment request (always the identical, persisted request).</summary>
public abstract record PaymentCreateOutcome
{
    private PaymentCreateOutcome()
    {
    }

    /// <summary>Payment answered with the payment (<c>201</c>, or <c>200</c> on a replay).</summary>
    public sealed record Accepted(Guid PaymentId) : PaymentCreateOutcome;

    /// <summary>Payment refused definitively; nothing was created.</summary>
    public sealed record Refused(PaymentRefusal Reason) : PaymentCreateOutcome;

    /// <summary>No definitive answer, or an answer the saga cannot accept.</summary>
    public sealed record Failed(StepFailure Failure) : PaymentCreateOutcome;
}

/// <summary>The outcome of the cart completion (ADR-032 section 3): best effort, never compensated.</summary>
public enum CartCompletionOutcome
{
    /// <summary>Cart answered (cleared, cart changed, or no cart): nothing more to do.</summary>
    Answered,

    /// <summary>Cart gave no usable answer; retried a few times.</summary>
    Failed,
}

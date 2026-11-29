namespace EnterpriseCommerce.Payment.Domain.Payments;

/// <summary>The internal status of a payment (ADR-034 section 5). The customer sees a coarser public status.</summary>
public enum PaymentStatus
{
    /// <summary>Recorded; the charge has never been sent.</summary>
    Initiated,

    /// <summary>The provider accepted the charge; its result is pending.</summary>
    Processing,

    /// <summary>A charge was sent and its outcome is unknown: reconciled by querying the provider with the same key.</summary>
    Unresolved,

    /// <summary>Charged.</summary>
    Succeeded,

    /// <summary>Terminal: nothing was charged.</summary>
    Failed,

    /// <summary>A succeeded charge whose order closed: a refund is being sent or reconciled.</summary>
    RefundPending,

    /// <summary>Terminal: the charge is fully refunded.</summary>
    Refunded,

    /// <summary>Automatic work stopped; an operator requeues the payment to its <c>ResumeStatus</c>.</summary>
    RequiresIntervention,
}

/// <summary>Why a payment failed without a charge (an open set in the contract and the events).</summary>
public enum PaymentFailureReason
{
    /// <summary>The provider definitively declined the charge.</summary>
    Declined,

    /// <summary>Never sent before <c>payBy</c>, or definitively not found after it.</summary>
    PaymentWindowElapsed,

    /// <summary>The order closed before anything was sent.</summary>
    OrderClosed,
}

/// <summary>Why automatic work stopped (ADR-034 section 5).</summary>
public enum InterventionReason
{
    /// <summary>No definitive outcome within the reconciliation timeout.</summary>
    ReconciliationTimedOut,

    /// <summary>The refund attempts of a round are exhausted.</summary>
    RefundFailed,

    /// <summary>An answer that contradicts the recorded operation.</summary>
    ProviderContractViolation,
}

/// <summary>What Payment learned of the order's outcome from Order's events (ADR-036 section 5).</summary>
public enum OrderOutcome
{
    /// <summary>Nothing is known yet.</summary>
    Pending,

    /// <summary>The order was confirmed with this payment.</summary>
    Confirmed,

    /// <summary>The order was cancelled or expired: no charge may be kept.</summary>
    Closed,
}

/// <summary>A financial operation at the provider.</summary>
public enum OperationKind
{
    Charge,

    Refund,
}

/// <summary>The status of one provider operation, as Payment last learned it.</summary>
public enum OperationStatus
{
    /// <summary>To be sent: never sent, or definitively not found at the provider and to be sent again with the same key.</summary>
    Created,

    /// <summary>Sent; no definitive answer yet (an unknown or unavailable answer, or a crash after sending).</summary>
    InFlight,

    /// <summary>The provider accepted it; its result is pending.</summary>
    Pending,

    Succeeded,

    /// <summary>A definitive refusal: a declined charge, or a failed refund.</summary>
    Failed,

    /// <summary>Definitively never executed: not found at the provider after the window, and never sent again.</summary>
    Abandoned,
}

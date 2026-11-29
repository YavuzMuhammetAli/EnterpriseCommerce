namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>
/// The public status of an order (ADR-031 section 2, amending ADR-013 rule 3; ADR-035 sections 4 and 5). The contract
/// treats it as an open set.
/// </summary>
public enum OrderStatus
{
    /// <summary>The order is recorded and its stock is being reserved: ADR-013's pending (draft).</summary>
    Pending,

    /// <summary>Every line's stock is reserved until the payment deadline; the order waits for a payment result.</summary>
    AwaitingPayment,

    /// <summary>Terminal: no stock is held for the order (refused, unavailable, or given up).</summary>
    CheckoutFailed,

    /// <summary>Terminal: the customer cancelled while the order awaited payment.</summary>
    Cancelled,

    /// <summary>Terminal: the payment window ended, or the reservation expired, before a payment result.</summary>
    Expired,

    /// <summary>
    /// The checkout completed (ADR-013 rule 4, ADR-035 section 5): a matching payment succeeded and the reservation is
    /// committed. No Phase 8 transition leaves it.
    /// </summary>
    Confirmed,
}

/// <summary>Why a checkout failed (an open set in the contract).</summary>
public enum CheckoutFailureReason
{
    /// <summary>Inventory refused the reservation: at least one line lacks available stock.</summary>
    InsufficientStock,

    /// <summary>Inventory tracks no item for at least one variant of the order.</summary>
    ItemNotStocked,

    /// <summary>Inventory gave no definitive answer within the reservation timeout.</summary>
    InventoryUnavailable,

    /// <summary>The reservation had already expired when Order learned of it.</summary>
    ReservationExpired,

    /// <summary>Payment definitively declined the order's payment (ADR-035 section 4); its stock is released.</summary>
    PaymentDeclined,
}

/// <summary>Why an order that awaited payment closed (an open set in the contract).</summary>
public enum OrderClosedReason
{
    /// <summary>The customer cancelled.</summary>
    CustomerRequested,

    /// <summary>Order's own payment deadline passed.</summary>
    PaymentWindowElapsed,

    /// <summary>Inventory expired the reservation before the deadline was handled.</summary>
    ReservationExpired,
}

/// <summary>Inventory's status of the order's reservation, as Order last learned it (never the authority).</summary>
public enum ReservationState
{
    /// <summary>The reservation was requested, but no answer has been recorded yet.</summary>
    Unknown,

    Active,

    Committed,

    Released,

    Expired,
}

/// <summary>The outcome of a customer's cancellation request.</summary>
public enum CancelOutcome
{
    /// <summary>The order was awaiting payment and is now cancelled.</summary>
    Cancelled,

    /// <summary>The order was already cancelled: nothing changed.</summary>
    AlreadyCancelled,

    /// <summary>The order is in a status that cannot be cancelled, or its payment already succeeded: nothing changed.</summary>
    NotCancellable,
}

/// <summary>The outcome of a customer's payment request (ADR-035 section 2).</summary>
public enum PaymentRequestOutcome
{
    /// <summary>The payment is requested now.</summary>
    Requested,

    /// <summary>A payment was already requested with the same method: nothing changed.</summary>
    AlreadyRequested,

    /// <summary>A payment was already requested with another method: nothing changed.</summary>
    DifferentMethod,

    /// <summary>The order does not await payment: nothing changed.</summary>
    NotPayable,

    /// <summary>The order's <c>payBy</c> has passed: nothing changed.</summary>
    WindowElapsed,
}

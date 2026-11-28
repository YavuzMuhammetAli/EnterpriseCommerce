namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>
/// The public status of an order (ADR-031 section 2, amending ADR-013 rule 3). The contract treats it as an open set.
/// <c>Confirmed</c> (stock reserved, payment succeeded, reservation committed) belongs to Payment (Phase 8) and has no
/// value here, so no Phase 7 code can reach it.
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

    /// <summary>The order is in a status that cannot be cancelled: nothing changed.</summary>
    NotCancellable,
}

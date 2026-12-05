namespace EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

/// <summary>
/// What changed a fulfillment (ADR-037 section 3). The names are stored in the history and returned by the API as an
/// open set, so they are a contract.
/// </summary>
public enum FulfillmentAction
{
    Create,
    StartPreparation,
    MarkPacked,
    RegisterShipment,
    UpdateTracking,
    Dispatch,
    ConfirmDelivery,
    Close,
    FlagIntervention,
}

/// <summary>Who caused a transition. The merchant user's subject is stored with it and never returned.</summary>
public enum ActorType
{
    Merchant,
    System,
}

/// <summary>The status of a shipment, which follows its fulfillment (ADR-037 section 4).</summary>
public enum ShipmentStatus
{
    Registered,
    Dispatched,
    Delivered,
}

/// <summary>How a shipment is handled. <see cref="Manual"/> is the only kind: the merchant states every fact.</summary>
public enum ShipmentProviderKind
{
    Manual,
}

/// <summary>
/// The answer of the pure check of an action against a fulfillment's current state, in the order the write rules apply
/// (ADR-037 section 8): a repeat first, then legality.
/// </summary>
public enum TransitionCheck
{
    /// <summary>The action's target already holds: an idempotent no-op.</summary>
    AlreadyInEffect,

    /// <summary>The action is legal and would change the fulfillment.</summary>
    Allowed,

    /// <summary>The status does not allow the action.</summary>
    InvalidTransition,

    /// <summary>The action needs a registered shipment and there is none.</summary>
    ShipmentRequired,
}

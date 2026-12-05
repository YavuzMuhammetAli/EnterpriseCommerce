namespace EnterpriseCommerce.Fulfillment.Application.Fulfillments;

/// <summary>An option of a variant, as returned.</summary>
public sealed record LineOptionView(string Key, string Value);

/// <summary>A line of the merchant's representation (FULFILLMENT_API_CONTRACT.md section 3.1). No price.</summary>
public sealed record MerchantLineView(
    int LineNumber,
    Guid ProductId,
    Guid VariantId,
    string Sku,
    string Name,
    IReadOnlyList<LineOptionView> Options,
    int Quantity);

/// <summary>The merchant's shipment. <c>Note</c> is merchant-only. A tracking reference is not proof of delivery.</summary>
public sealed record MerchantShipmentView(
    string ProviderKind,
    string Status,
    string CarrierName,
    string? TrackingReference,
    string? Note,
    DateTimeOffset RegisteredAt,
    DateTimeOffset? DispatchedAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// The merchant's representation of a fulfillment. It never contains the customer subject, an actor subject, an address
/// or a price (ADR-037 section 7).
/// </summary>
public sealed record MerchantFulfillmentView(
    Guid Id,
    Guid TenantId,
    Guid OrderId,
    string OrderNumber,
    int Version,
    string Status,
    DateTimeOffset OrderConfirmedAt,
    IReadOnlyList<MerchantLineView> Lines,
    int LineCount,
    MerchantShipmentView? Shipment,
    bool InterventionRequired,
    string? InterventionReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>One item of the merchant's list.</summary>
public sealed record FulfillmentSummary(
    Guid Id,
    Guid OrderId,
    string OrderNumber,
    int Version,
    string Status,
    int LineCount,
    string? CarrierName,
    string? TrackingReference,
    bool InterventionRequired,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>One history row for a merchant. The actor's subject is never part of it.</summary>
public sealed record HistoryItemView(string Action, string? FromStatus, string ToStatus, string ActorType, DateTimeOffset At, string? Detail);

/// <summary>A line of the customer's view: no product or variant ID and no price.</summary>
public sealed record CustomerLineView(int LineNumber, string Sku, string Name, IReadOnlyList<LineOptionView> Options, int Quantity);

/// <summary>The customer's shipment: shown only once dispatched, and never with the merchant's note.</summary>
public sealed record CustomerShipmentView(string Status, string CarrierName, string? TrackingReference, DateTimeOffset? DispatchedAt, DateTimeOffset? DeliveredAt);

/// <summary>One status change of the customer's history: the status and the time only.</summary>
public sealed record CustomerHistoryItemView(string Status, DateTimeOffset At);

/// <summary>The customer's view of their order's fulfillment (FULFILLMENT_API_CONTRACT.md section 7).</summary>
public sealed record CustomerFulfillmentView(
    Guid OrderId,
    string OrderNumber,
    int Version,
    string Status,
    IReadOnlyList<CustomerLineView> Lines,
    CustomerShipmentView? Shipment,
    IReadOnlyList<CustomerHistoryItemView> History,
    DateTimeOffset UpdatedAt);

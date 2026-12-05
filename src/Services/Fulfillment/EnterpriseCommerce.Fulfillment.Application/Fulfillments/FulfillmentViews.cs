using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.Application.Fulfillments;

/// <summary>
/// Maps the aggregate to its representations. The two audiences have separate views, so a field one may not see cannot
/// reach the other by a mapping slip: the merchant view has no customer subject, and the customer view has no note,
/// product identity, actor, intervention detail or undispatched shipment.
/// </summary>
public static class FulfillmentViews
{
    public static MerchantFulfillmentView ToMerchant(FulfillmentAggregate fulfillment)
    {
        ArgumentNullException.ThrowIfNull(fulfillment);
        return new MerchantFulfillmentView(
            fulfillment.Id,
            fulfillment.TenantId,
            fulfillment.OrderId,
            fulfillment.OrderNumber,
            fulfillment.Version,
            fulfillment.Status.ToString(),
            fulfillment.OrderConfirmedAt,
            [.. fulfillment.Lines.OrderBy(line => line.LineNumber).Select(line => new MerchantLineView(
                line.LineNumber, line.ProductId, line.VariantId, line.Sku, line.Name, Options(line), line.Quantity))],
            fulfillment.Lines.Count,
            fulfillment.Shipment is { } shipment
                ? new MerchantShipmentView(
                    shipment.ProviderKind.ToString(),
                    shipment.Status.ToString(),
                    shipment.CarrierName,
                    shipment.TrackingReference,
                    shipment.Note,
                    shipment.RegisteredAt,
                    shipment.DispatchedAt,
                    shipment.DeliveredAt,
                    shipment.UpdatedAt)
                : null,
            fulfillment.InterventionRequired,
            fulfillment.InterventionReason,
            fulfillment.CreatedAt,
            fulfillment.UpdatedAt);
    }

    public static HistoryItemView ToHistoryItem(FulfillmentTransition transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        return new HistoryItemView(
            transition.Action.ToString(),
            transition.FromStatus?.ToString(),
            transition.ToStatus.ToString(),
            transition.ActorType.ToString(),
            transition.OccurredAt,
            transition.Detail);
    }

    /// <summary>
    /// The customer's view. The history lists status changes only, oldest first: rows whose status did not change
    /// (shipment amendments, tracking updates, intervention flags) are not shown. A shipment appears once dispatched.
    /// </summary>
    public static CustomerFulfillmentView ToCustomer(FulfillmentAggregate fulfillment)
    {
        ArgumentNullException.ThrowIfNull(fulfillment);
        return new CustomerFulfillmentView(
            fulfillment.OrderId,
            fulfillment.OrderNumber,
            fulfillment.Version,
            fulfillment.Status.ToString(),
            [.. fulfillment.Lines.OrderBy(line => line.LineNumber).Select(line => new CustomerLineView(
                line.LineNumber, line.Sku, line.Name, Options(line), line.Quantity))],
            fulfillment.Shipment is { Status: ShipmentStatus.Dispatched or ShipmentStatus.Delivered } shipment
                ? new CustomerShipmentView(shipment.Status.ToString(), shipment.CarrierName, shipment.TrackingReference, shipment.DispatchedAt, shipment.DeliveredAt)
                : null,
            [.. fulfillment.Transitions
                .Where(transition => transition.FromStatus != transition.ToStatus)
                .OrderBy(transition => transition.OccurredAt)
                .Select(transition => new CustomerHistoryItemView(transition.ToStatus.ToString(), transition.OccurredAt))],
            fulfillment.UpdatedAt);
    }

    private static List<LineOptionView> Options(FulfillmentLine line) => [.. line.Options.Select(option => new LineOptionView(option.Key, option.Value))];
}

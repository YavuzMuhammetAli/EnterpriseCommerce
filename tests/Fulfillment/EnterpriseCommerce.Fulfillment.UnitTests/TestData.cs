using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.UnitTests;

/// <summary>Builders of valid domain objects, so a test states only what it varies.</summary>
internal static class TestData
{
    public static readonly Guid TenantId = Guid.Parse("0193b6a0-11aa-7bbb-8ccc-0d0e0f101112");
    public static readonly Guid OtherTenantId = Guid.Parse("0193b6a0-22aa-7bbb-8ccc-0d0e0f101112");
    public static readonly Guid OrderId = Guid.Parse("0193c0a0-0000-7000-8000-000000000001");
    public static readonly DateTimeOffset T0 = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    public const string Customer = "0193b6a1-aaaa-7bbb-8ccc-0d0e0f101113";
    public const string MerchantSubject = "merchant-user-1";
    public const string Correlation = "corr-1";

    public static Actor Merchant => Actor.Merchant(MerchantSubject);

    public static SnapshotLine Line(int number = 1, int quantity = 3) =>
        new(number, Guid.NewGuid(), Guid.NewGuid(), $"SKU-{number}", $"Product {number}", [new LineOption("size", "M")], quantity);

    public static OrderSnapshot Snapshot(
        Guid? orderId = null,
        Guid? tenantId = null,
        string customer = Customer,
        IReadOnlyList<SnapshotLine>? lines = null)
    {
        var snapshot = OrderSnapshot.TryCreate(
            orderId ?? OrderId, tenantId ?? TenantId, "EC-0000000042", customer, "EUR", T0, lines ?? [Line(1), Line(2, 1)], out var problem);
        return snapshot ?? throw new InvalidOperationException($"The test snapshot is invalid: {problem}");
    }

    public static ShipmentDraft Draft(string carrier = "Example Post", string? tracking = "EX123456789", string? note = "Fragile")
    {
        var draft = ShipmentDraft.TryCreate(carrier, tracking, note, out var errors);
        return draft ?? throw new InvalidOperationException(string.Join(";", errors.Keys));
    }

    public static FulfillmentAggregate Pending(Guid? orderId = null, Guid? tenantId = null) =>
        FulfillmentAggregate.Create(Guid.NewGuid(), Snapshot(orderId, tenantId), Correlation, T0);

    /// <summary>A fulfillment driven to the status through the public transitions, with its events cleared.</summary>
    public static FulfillmentAggregate At(FulfillmentStatus status, bool withShipment = false)
    {
        var fulfillment = Pending();
        var now = T0;
        if (status == FulfillmentStatus.Cancelled)
        {
            fulfillment.ApplyClosure("OrderCancelled", Correlation, now.AddMinutes(1));
        }

        if (status >= FulfillmentStatus.Preparing && status != FulfillmentStatus.Cancelled)
        {
            fulfillment.StartPreparation(Merchant, Correlation, now.AddMinutes(1));
        }

        if (status >= FulfillmentStatus.Packed && status != FulfillmentStatus.Cancelled)
        {
            fulfillment.MarkPacked(Merchant, Correlation, now.AddMinutes(2));
        }

        if ((status >= FulfillmentStatus.Shipped && status != FulfillmentStatus.Cancelled) || (withShipment && status == FulfillmentStatus.Packed))
        {
            fulfillment.RegisterShipment(Draft(), Merchant, Correlation, now.AddMinutes(3));
        }

        if (status is FulfillmentStatus.Shipped or FulfillmentStatus.Delivered)
        {
            fulfillment.Dispatch(Merchant, Correlation, now.AddMinutes(4));
        }

        if (status == FulfillmentStatus.Delivered)
        {
            fulfillment.ConfirmDelivery(Merchant, Correlation, now.AddMinutes(5));
        }

        fulfillment.ClearDomainEvents();
        return fulfillment;
    }
}

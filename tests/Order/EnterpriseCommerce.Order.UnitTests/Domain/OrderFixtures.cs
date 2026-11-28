using System.Security.Cryptography;
using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.UnitTests.Domain;

/// <summary>Valid orders, sagas and Inventory answers for the domain tests.</summary>
internal static class OrderFixtures
{
    public static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
    public static readonly Guid Merchant = Guid.Parse("019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b");
    public const string Customer = "customer-1";
    public const string Lease = "worker-1";

    public static readonly CheckoutPolicy Policy = new();

    public static ProductSnapshot Snapshot(decimal price = 19.99m, string currency = "EUR", Guid? variantId = null) =>
        ProductSnapshot.TryCreate(
            Guid.CreateVersion7(),
            variantId ?? Guid.CreateVersion7(),
            "BS-M",
            "Blue shirt",
            [new VariantOption("size", "M")],
            "https://cdn.example.com/a.jpg",
            "Front",
            price,
            currency)!;

    public static PlaceOrder Command(IReadOnlyList<(ProductSnapshot Snapshot, int Quantity)>? lines = null, string currency = "EUR") => new(
        Guid.CreateVersion7(),
        OrderNumbers.Format(42),
        Customer,
        Merchant,
        currency,
        Guid.CreateVersion7(),
        4,
        "key-1",
        SHA256.HashData("request"u8),
        "corr-1",
        lines ?? [(Snapshot(), 3)],
        900);

    public static CustomerOrder Place(params (decimal Price, int Quantity)[] lines) =>
        CustomerOrder.Place(Command(lines.Length == 0 ? null : [.. lines.Select(line => (Snapshot(line.Price), line.Quantity))]), Now);

    public static (CustomerOrder Order, CheckoutSaga Saga) Started(params (decimal Price, int Quantity)[] lines)
    {
        var order = Place(lines);
        return (order, CheckoutSaga.Start(order.Id, Now, Lease, Now.AddMinutes(1)));
    }

    /// <summary>Inventory's answer for exactly the order's lines.</summary>
    public static ReservationRecord Answer(CustomerOrder order, ReservationState status = ReservationState.Active, Guid? id = null, DateTimeOffset? expiresAt = null, long version = 1) => new(
        id ?? Guid.CreateVersion7(),
        status,
        expiresAt ?? Now.AddMinutes(15),
        version,
        [.. order.Lines.Select(line => new ReservationLineRecord(line.VariantId, Guid.CreateVersion7(), line.Quantity))]);

    /// <summary>An order that awaits payment, with its saga in the deadline state.</summary>
    public static (CustomerOrder Order, CheckoutSaga Saga, ReservationRecord Reservation) Awaiting()
    {
        var (order, saga) = Started();
        var reservation = Answer(order);
        saga.ApplyReservationOutcome(order, new ReservationOutcome.Obtained(reservation), Now, Policy, 0.5);
        return (order, saga, reservation);
    }
}

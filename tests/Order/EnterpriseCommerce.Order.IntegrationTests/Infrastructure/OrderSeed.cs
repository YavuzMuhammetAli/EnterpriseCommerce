using System.Security.Cryptography;
using System.Text;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.IntegrationTests.Infrastructure;

/// <summary>Places orders directly through the real write gate, for the persistence tests.</summary>
internal static class OrderSeed
{
    public static readonly Guid Merchant = Guid.Parse("019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b");

    public static ProductSnapshot Snapshot(decimal price = 19.99m, Guid? variantId = null) =>
        ProductSnapshot.TryCreate(Guid.CreateVersion7(), variantId ?? Guid.CreateVersion7(), "BS-M", "Blue shirt", [new VariantOption("size", "M")], "https://cdn.example.com/a.jpg", "Front", price, "EUR")!;

    public static PlaceOrder Command(string orderNumber, string customer, string key, Guid? cartId = null, int cartVersion = 4, IReadOnlyList<(ProductSnapshot, int)>? lines = null) => new(
        Guid.CreateVersion7(),
        orderNumber,
        customer,
        Merchant,
        "EUR",
        cartId ?? Guid.CreateVersion7(),
        cartVersion,
        key,
        SHA256.HashData(Encoding.UTF8.GetBytes(key)),
        "corr-seed",
        lines ?? [(Snapshot(), 3), (Snapshot(5m), 1)],
        900);

    /// <summary>Places a pending order and its saga in one transaction; returns the order ID.</summary>
    public static Task<Guid> PlaceAsync(IOrderWriteGate gate, string customer, string? key = null, Guid? cartId = null, int cartVersion = 4) =>
        gate.ExecuteAsync("seed-place", async (session, cancellationToken) =>
        {
            var number = await session.NextOrderNumberAsync(cancellationToken);
            var order = CustomerOrder.Place(Command(number, customer, key ?? $"key-{Guid.NewGuid():N}", cartId, cartVersion), session.Now);
            session.Add(order, CheckoutSaga.Start(order.Id, session.Now, "seed", session.Now.AddMinutes(1)));
            return WriteDecision.Commit(order.Id);
        }, TestContext.Current.CancellationToken);

    /// <summary>Applies an active reservation to a placed order: it awaits payment, and its event is staged.</summary>
    public static Task AwaitPaymentAsync(IOrderWriteGate gate, Guid orderId) =>
        gate.ExecuteAsync("seed-reserve", async (session, cancellationToken) =>
        {
            var locked = (await session.LockAsync(orderId, cancellationToken))!;
            session.UseMessageMetadata(MessageMetadata.ForRequest("corr-seed")!);
            var reservation = new ReservationRecord(
                Guid.CreateVersion7(),
                ReservationState.Active,
                session.Now.AddMinutes(15),
                1,
                [.. locked.Order.Lines.Select(line => new ReservationLineRecord(line.VariantId, Guid.CreateVersion7(), line.Quantity))]);
            locked.Saga.ApplyReservationOutcome(locked.Order, new ReservationOutcome.Obtained(reservation), session.Now, new CheckoutPolicy(), 0.5);
            return WriteDecision.Commit(true);
        }, TestContext.Current.CancellationToken);
}

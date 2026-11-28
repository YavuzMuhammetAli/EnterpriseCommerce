using System.Text.Json;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Order.IntegrationTests.Persistence;

/// <summary>
/// The order's persistence on a real SQL Server (ADR-031 sections 3 and 7, ADR-033 section 2): the round trip of the
/// aggregate and its saga, the unique rules behind idempotency and the cart claim, and the transactional outbox.
/// </summary>
public sealed class PersistenceTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private static string NewCustomer() => $"customer-{Guid.NewGuid():N}";

    [Fact]
    public async Task APlacedOrder_RoundTrips_WithItsSnapshotsTotalsReservationRequestAndSaga()
    {
        database.RequireAvailable();
        var customer = NewCustomer();
        var orderId = await OrderSeed.PlaceAsync(database.Gate(), customer, "key-roundtrip");

        var queries = database.Queries(out var scope);
        using (scope)
        {
            var view = (await queries.GetAsync(customer, orderId, TestContext.Current.CancellationToken))!;
            Assert.Matches("^EC-[0-9]{10}$", view.OrderNumber);
            Assert.Equal((OrderStatus.Pending, 1, 64.97m, 64.97m, "EUR"), (view.Status, view.Version, view.Subtotal, view.Total, view.Currency));
            Assert.Equal([(1, 3, 19.99m, 59.97m), (2, 1, 5m, 5m)], view.Lines.Select((line, index) => (index + 1, line.Quantity, line.UnitPrice, line.LineTotal)));
            Assert.Equal([new VariantOption("size", "M")], view.Lines[0].Options);
            Assert.Equal(OrderStatus.Pending, Assert.Single(view.History).Status);
            Assert.Null(await queries.GetAsync(NewCustomer(), orderId, TestContext.Current.CancellationToken));
        }

        await using var context = database.CreateContext();
        var saga = await context.CheckoutSagas.AsNoTracking().SingleAsync(s => s.OrderId == orderId, TestContext.Current.CancellationToken);
        Assert.Equal((CheckoutSagaState.ReservingStock, CartCompletionState.Pending, "seed"), (saga.State, saga.CartCompletion, saga.LeaseOwner));
        var reservation = await context.Orders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.Reservation).SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(($"order-{orderId:D}", 900, ReservationState.Unknown), (reservation.IdempotencyKey, reservation.ExpiresInSeconds, reservation.Status));
    }

    [Fact]
    public async Task OrderNumbers_AreUnique_UnderConcurrentPlacement()
    {
        database.RequireAvailable();
        var gate = database.Gate();

        var ids = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => OrderSeed.PlaceAsync(gate, NewCustomer())));

        Assert.Equal(16, await database.ScalarAsync<int>($"SELECT COUNT(DISTINCT OrderNumber) FROM Orders WHERE Id IN ({string.Join(",", ids.Select(id => $"'{id}'"))})"));
    }

    [Fact]
    public async Task TheIdempotencyKey_IsUniquePerCustomer_NotAcrossCustomers()
    {
        database.RequireAvailable();
        var customer = NewCustomer();
        await OrderSeed.PlaceAsync(database.Gate(), customer, "shared-key");

        var conflict = await Assert.ThrowsAsync<OrderWriteConflictException>(() => OrderSeed.PlaceAsync(database.Gate(), customer, "shared-key"));
        Assert.Equal(OrderWriteConflict.IdempotencyKey, conflict.Conflict);

        await OrderSeed.PlaceAsync(database.Gate(), NewCustomer(), "shared-key");
    }

    [Fact]
    public async Task OneCartVersion_IsClaimedByOneActiveOrder_UntilItsCheckoutFails()
    {
        database.RequireAvailable();
        var customer = NewCustomer();
        var cart = Guid.CreateVersion7();
        var first = await OrderSeed.PlaceAsync(database.Gate(), customer, cartId: cart, cartVersion: 7);

        var conflict = await Assert.ThrowsAsync<OrderWriteConflictException>(() => OrderSeed.PlaceAsync(database.Gate(), customer, cartId: cart, cartVersion: 7));
        Assert.Equal(OrderWriteConflict.CartClaim, conflict.Conflict);
        await OrderSeed.PlaceAsync(database.Gate(), customer, cartId: cart, cartVersion: 8);

        await database.Gate().ExecuteAsync("fail", async (session, cancellationToken) =>
        {
            var locked = (await session.LockAsync(first, cancellationToken))!;
            Assert.Equal(first, await session.FindCartClaimAsync(customer, cart, 7, cancellationToken));
            locked.Saga.ApplyReservationOutcome(locked.Order, new ReservationOutcome.Refused(CheckoutFailureReason.InsufficientStock), session.Now, new CheckoutPolicy(), 0.5);
            return WriteDecision.Commit(true);
        }, TestContext.Current.CancellationToken);

        await OrderSeed.PlaceAsync(database.Gate(), customer, cartId: cart, cartVersion: 7);
    }

    [Fact]
    public async Task ATransition_CommitsTheOrderHistorySagaAttemptAndOutboxRowTogether()
    {
        database.RequireAvailable();
        var orderId = await OrderSeed.PlaceAsync(database.Gate(), NewCustomer());

        await OrderSeed.AwaitPaymentAsync(database.Gate(), orderId);

        Assert.Equal(("AwaitingPayment", 2, 2), (
            await database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'"),
            await database.ScalarAsync<int>($"SELECT Version FROM Orders WHERE Id = '{orderId}'"),
            await database.ScalarAsync<int>($"SELECT COUNT(*) FROM OrderStatusChanges WHERE OrderId = '{orderId}'")));
        Assert.Equal(("AwaitingPayment", "Active", 2), (
            await database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'"),
            await database.ScalarAsync<string>($"SELECT Status FROM OrderReservations WHERE OrderId = '{orderId}'"),
            await database.ScalarAsync<int>($"SELECT COUNT(*) FROM OrderReservationLines WHERE OrderId = '{orderId}'")));
        Assert.Equal(1, await database.ScalarAsync<int>($"SELECT COUNT(*) FROM CheckoutSagaAttempts WHERE OrderId = '{orderId}'"));

        var envelope = await database.ScalarAsync<string>($"SELECT Envelope FROM OutboxMessages WHERE EventType = 'OrderAwaitingPayment' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'");
        using var document = JsonDocument.Parse(envelope);
        Assert.Equal((OrderSeed.Merchant.ToString("D"), "corr-seed"), (document.RootElement.GetProperty("tenantId").GetString(), document.RootElement.GetProperty("correlationId").GetString()));
        Assert.Equal(OrderSeed.Merchant.ToString("D"), await database.ScalarAsync<string>($"SELECT MessageKey FROM OutboxMessages WHERE JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'"));
    }

    [Fact]
    public async Task ARejectedOutboxRow_RollsTheTransitionBack()
    {
        database.RequireAvailable();
        var orderId = await OrderSeed.PlaceAsync(database.Gate(), NewCustomer());
        await database.ExecuteAsync("ALTER TABLE OutboxMessages WITH NOCHECK ADD CONSTRAINT CK_Test_RejectOutbox CHECK (EventType <> 'OrderAwaitingPayment')");
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => OrderSeed.AwaitPaymentAsync(database.Gate(), orderId));
        }
        finally
        {
            await database.ExecuteAsync("ALTER TABLE OutboxMessages DROP CONSTRAINT CK_Test_RejectOutbox");
        }

        Assert.Equal(("Pending", "ReservingStock", "Unknown", 0), (
            await database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'"),
            await database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'"),
            await database.ScalarAsync<string>($"SELECT Status FROM OrderReservations WHERE OrderId = '{orderId}'"),
            await database.ScalarAsync<int>($"SELECT COUNT(*) FROM CheckoutSagaAttempts WHERE OrderId = '{orderId}'")));

        await OrderSeed.AwaitPaymentAsync(database.Gate(), orderId);
        Assert.Equal("AwaitingPayment", await database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'"));
    }

    [Fact]
    public async Task ATransitionWithEvents_AndNoMessageMetadata_FailsClosed()
    {
        database.RequireAvailable();
        var orderId = await OrderSeed.PlaceAsync(database.Gate(), NewCustomer());

        await Assert.ThrowsAsync<InvalidOperationException>(() => database.Gate().ExecuteAsync("no-metadata", async (session, cancellationToken) =>
        {
            var locked = (await session.LockAsync(orderId, cancellationToken))!;
            var reservation = new ReservationRecord(Guid.CreateVersion7(), ReservationState.Active, session.Now.AddMinutes(15), 1,
                [.. locked.Order.Lines.Select(line => new ReservationLineRecord(line.VariantId, Guid.CreateVersion7(), line.Quantity))]);
            locked.Saga.ApplyReservationOutcome(locked.Order, new ReservationOutcome.Obtained(reservation), session.Now, new CheckoutPolicy(), 0.5);
            return WriteDecision.Commit(true);
        }, TestContext.Current.CancellationToken));

        Assert.Equal("Pending", await database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'"));
    }

    [Fact]
    public async Task TheCustomersList_IsNewestFirst_Paged_AndScopedToTheCustomer()
    {
        database.RequireAvailable();
        var customer = NewCustomer();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add(await OrderSeed.PlaceAsync(database.Gate(), customer));
        }

        await OrderSeed.PlaceAsync(database.Gate(), NewCustomer());

        var queries = database.Queries(out var scope);
        using (scope)
        {
            PageRequest.TryCreate(1, 2, out var first, out _);
            PageRequest.TryCreate(2, 2, out var second, out _);
            var page1 = await queries.ListAsync(customer, first!, TestContext.Current.CancellationToken);
            var page2 = await queries.ListAsync(customer, second!, TestContext.Current.CancellationToken);

            Assert.Equal(3, page1.TotalCount);
            Assert.Equal([ids[2], ids[1]], page1.Items.Select(item => item.Id));
            Assert.Equal([ids[0]], page2.Items.Select(item => item.Id));
            Assert.Equal((64.97m, 2), (page1.Items[0].Total, page1.Items[0].LineCount));
        }
    }
}

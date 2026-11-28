using System.Net;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Order.IntegrationTests.Api;

/// <summary>
/// Cancellation (ADR-031 section 8, ORDER_API_CONTRACT.md section 6): an order awaiting payment is cancelled at once,
/// and its reservation is released as compensation by the saga, retried until Inventory answers.
/// </summary>
public sealed class CancellationApiTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    [Fact]
    public async Task CancellingAnAwaitingOrder_ClosesItAtOnce_PublishesTheFact_AndTheSagaReleasesTheStock()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        Assert.Equal(98, shop.Available());

        using (var cancel = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel"))
        {
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
            var order = await OrderApiFixture.ReadAsync(cancel);
            Assert.Equal(("Cancelled", "CustomerRequested"), (order.GetProperty("status").GetString(), order.GetProperty("closedReason").GetString()));
        }

        Assert.Equal(98, shop.Available());
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE EventType = 'OrderCancelled' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'"));

        Assert.True(await fixture.RunSagaAsync(orderId));

        Assert.Equal(100, shop.Available());
        Assert.Equal("Released", fixture.Stubs.Inventory.Find(shop.Merchant, shop.ReservationKey(orderId))!.Value.Status);
        Assert.Equal("Completed", await fixture.Database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'"));
    }

    [Fact]
    public async Task ARepeatedCancellation_Is200_AndChangesNothing()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using (await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel"))
        {
        }

        using var again = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel");

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(3, (await OrderApiFixture.ReadAsync(again)).GetProperty("version").GetInt32());
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE EventType = 'OrderCancelled' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'"));
    }

    [Fact]
    public async Task AFailedCheckout_IsNotCancellable()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture, quantity: 5, stock: 1);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();

        using var cancel = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel");

        Assert.Equal("CheckoutFailed", (await OrderApiFixture.AssertProblemAsync(cancel, HttpStatusCode.Conflict, "order-not-cancellable")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task APendingOrder_IsNotCancellable_UntilItsReservationIsDecided()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.Answer(HttpStatusCode.ServiceUnavailable));
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Accepted)).GetProperty("id").GetGuid();

        using (var cancel = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel"))
        {
            Assert.Equal("Pending", (await OrderApiFixture.AssertProblemAsync(cancel, HttpStatusCode.Conflict, "order-not-cancellable")).GetProperty("status").GetString());
        }

        // Once its reservation is decided, the order can be cancelled.
        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));
        using var later = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel");
        Assert.Equal(HttpStatusCode.OK, later.StatusCode);
    }

    [Fact]
    public async Task AFailingRelease_IsRetried_UntilInventoryAnswers_AndALostAnswerIsNeverInterpreted()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using (await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel"))
        {
        }

        fixture.Stubs.Inventory.FailNextRelease(StubFailure.Answer(HttpStatusCode.InternalServerError));
        Assert.True(await fixture.RunSagaAsync(orderId));
        Assert.Equal(("ReleasingReservation", 1), await SagaAsync(orderId));
        Assert.Equal(98, shop.Available());

        // The release succeeds in Inventory, but its answer is lost: the saga retries and the repeat answers 200.
        fixture.Stubs.Inventory.FailNextRelease(StubFailure.LostAnswer);
        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));
        Assert.Equal(100, shop.Available());
        Assert.Equal(("ReleasingReservation", 2), await SagaAsync(orderId));

        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));
        Assert.Equal("Completed", (await SagaAsync(orderId)).State);
        Assert.Equal(100, shop.Available());
        Assert.Equal(3, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM CheckoutSagaAttempts WHERE OrderId = '{orderId}' AND Step = 'ReleasingReservation'"));
    }

    private async Task<(string State, int Attempts)> SagaAsync(Guid orderId) => (
        await fixture.Database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'"),
        await fixture.Database.ScalarAsync<int>($"SELECT Attempts FROM CheckoutSagas WHERE OrderId = '{orderId}'"));
}

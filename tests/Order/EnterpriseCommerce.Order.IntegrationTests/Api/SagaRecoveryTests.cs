using System.Net;
using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Order.IntegrationTests.Api;

/// <summary>
/// Recovery of the checkout saga at every gap between a remote call and its local write (ADR-031 sections 6 and 7):
/// lost answers, crashes, restarts, timeouts, expiry, the give-up and its resolution, the attempt bound, and two
/// workers on one database. Recovery never creates a second order, never reserves twice, and never hides a reservation.
/// </summary>
public sealed class SagaRecoveryTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    [Fact]
    public async Task InventoryDownAtCheckout_LeavesTheOrderPending_AndTheWorkerReservesItOnce()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.Timeout);

        var pending = await shop.CheckoutAsync(HttpStatusCode.Accepted);
        var orderId = pending.GetProperty("id").GetGuid();
        Assert.Equal("Pending", pending.GetProperty("status").GetString());
        Assert.Equal(100, shop.Available());

        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));

        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
        Assert.Equal(98, shop.Available());
        Assert.Equal(1, fixture.Stubs.Inventory.CountFor(shop.Merchant, shop.ReservationKey(orderId)));
    }

    [Fact]
    public async Task AReservationWhoseAnswerWasLost_IsRecoveredByTheIdenticalRequest_NeverReservedTwice()
    {
        // Inventory created the reservation, then the answer was lost (a timeout after the remote commit).
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.LostAnswer);

        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
        Assert.Equal(98, shop.Available());

        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal("AwaitingPayment", order.GetProperty("status").GetString());
        Assert.Equal(98, shop.Available());
        Assert.Equal(fixture.Stubs.Inventory.Find(shop.Merchant, shop.ReservationKey(orderId))!.Value.ExpiresAt, order.GetProperty("paymentDueAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task ARestartAfterTheOrderCommitted_ResumesItsSaga_InANewHost()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        Guid orderId;
        await using (var crashed = fixture.CreateFactory())
        {
            fixture.Stubs.Inventory.FailNextCreate(StubFailure.Timeout);
            using var response = await fixture.CheckoutAsync(shop.Customer, shop.CartVersion, factory: crashed);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            orderId = (await OrderApiFixture.ReadAsync(response)).GetProperty("id").GetGuid();
        }

        // The old host is gone with whatever it held in memory; only the database remains.
        await fixture.MakeDueAsync(orderId);
        await using var restarted = fixture.CreateFactory();
        Assert.True(await fixture.RunSagaAsync(orderId, restarted));

        Assert.Equal("AwaitingPayment", await fixture.Database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'"));
        Assert.Equal(98, shop.Available());
    }

    [Fact]
    public async Task ACrashBeforeTheReservationResultWasRecorded_IsResumedAfterTheLease_WithoutAReplayOfTheCart()
    {
        // The saga is leased to a holder that died (its lease expired) after Inventory reserved the stock.
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.LostAnswer);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
        await fixture.Database.ExecuteAsync($"UPDATE CheckoutSagas SET LeaseOwner = 'dead-instance', LeaseExpiresAt = DATEADD(SECOND, 30, SYSUTCDATETIME()), DueAt = DATEADD(SECOND, -1, SYSUTCDATETIME()), NextAttemptAt = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE OrderId = '{orderId}'");

        Assert.False(await fixture.RunSagaAsync(orderId), "A live lease is never claimed.");
        Assert.Equal("dead-instance", await fixture.Database.ScalarAsync<string>($"SELECT LeaseOwner FROM CheckoutSagas WHERE OrderId = '{orderId}'"));

        await fixture.Database.ExecuteAsync($"UPDATE CheckoutSagas SET LeaseExpiresAt = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE OrderId = '{orderId}'");
        Assert.True(await fixture.RunSagaAsync(orderId));
        Assert.Equal("AwaitingPayment", await fixture.Database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'"));
        Assert.Equal(98, shop.Available());
    }

    [Fact]
    public async Task AWorkerThatLostItsLease_NeverWritesItsOutcome()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.Timeout);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
        await fixture.Database.ExecuteAsync($"UPDATE CheckoutSagas SET LeaseOwner = 'someone-else', LeaseExpiresAt = DATEADD(MINUTE, 1, SYSUTCDATETIME()) WHERE OrderId = '{orderId}'");

        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICheckoutStepRunner>().RunAsync(orderId, "test-worker", TestContext.Current.CancellationToken);
        }

        Assert.Equal(("Pending", "someone-else"), (
            await fixture.Database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'"),
            await fixture.Database.ScalarAsync<string>($"SELECT LeaseOwner FROM CheckoutSagas WHERE OrderId = '{orderId}'")));

        // Leave nothing claimable behind for the other tests of the class.
        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));
    }

    [Fact]
    public async Task ThePaymentDeadline_ExpiresTheOrderAtOnce_ThenReleasesTheStock()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();

        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal(("Expired", "PaymentWindowElapsed"), (order.GetProperty("status").GetString(), order.GetProperty("closedReason").GetString()));
        Assert.Equal(100, shop.Available());
        Assert.Equal("Completed", await fixture.Database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'"));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE EventType = 'OrderExpired' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'"));
    }

    [Fact]
    public async Task AfterTheReservationTimeout_TheCheckoutFails_AndAReservationAnEarlierAttemptMade_IsReleased()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.LostAnswer);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Accepted)).GetProperty("id").GetGuid();
        Assert.Equal(98, shop.Available());

        // The timeout has passed since the step started, and Inventory is still failing: the attempt that gives up, and
        // the first attempt to resolve, which runs at once.
        await fixture.Database.ExecuteAsync($"UPDATE CheckoutSagas SET StepStartedAt = DATEADD(MINUTE, -10, SYSUTCDATETIME()) WHERE OrderId = '{orderId}'");
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.Answer(HttpStatusCode.BadGateway));
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.Answer(HttpStatusCode.BadGateway));
        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));

        var failed = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal(("CheckoutFailed", "InventoryUnavailable"), (failed.GetProperty("status").GetString(), failed.GetProperty("failureReason").GetString()));
        Assert.Equal("ResolvingUnconfirmedReservation", await fixture.Database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'"));
        Assert.Equal(98, shop.Available());

        // Inventory recovers: the identical create returns the earlier reservation, which is released.
        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));

        Assert.Equal(100, shop.Available());
        Assert.Equal("Released", fixture.Stubs.Inventory.Find(shop.Merchant, shop.ReservationKey(orderId))!.Value.Status);
        Assert.Equal("Completed", await fixture.Database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'"));
        Assert.Equal("CheckoutFailed", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task AContractDefect_StopsTheSaga_ForAnOperator_WithoutGuessing()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.Answer(HttpStatusCode.BadRequest));

        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Accepted)).GetProperty("id").GetGuid();

        Assert.Equal(("Stuck", "ReservingStock", "request-refused"), (
            await fixture.Database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'"),
            await fixture.Database.ScalarAsync<string>($"SELECT StuckInState FROM CheckoutSagas WHERE OrderId = '{orderId}'"),
            await fixture.Database.ScalarAsync<string>($"SELECT LastFailureCategory FROM CheckoutSagas WHERE OrderId = '{orderId}'")));
        Assert.Equal("Pending", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());

        // ORDER_OPERATIONS.md section 5: after the cause is fixed, the operator's requeue resumes the step.
        await fixture.Database.ExecuteAsync($"UPDATE CheckoutSagas SET State = StuckInState, StuckInState = NULL, Attempts = 0, StepStartedAt = SYSUTCDATETIME(), NextAttemptAt = SYSUTCDATETIME(), DueAt = SYSUTCDATETIME() WHERE OrderId = '{orderId}' AND State = 'Stuck'");
        Assert.True(await fixture.RunSagaAsync(orderId));
        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task TheAttemptBound_StopsATransientFailureFromRetryingForever()
    {
        fixture.RequireAvailable();
        await using var bounded = fixture.CreateFactory(builder => builder.UseSetting("Order:Checkout:MaxAttempts", "2"));
        var shop = Shop.Open(fixture);
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.Answer(HttpStatusCode.ServiceUnavailable));
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.Answer(HttpStatusCode.ServiceUnavailable));

        using var response = await fixture.CheckoutAsync(shop.Customer, shop.CartVersion, factory: bounded);
        var orderId = (await OrderApiFixture.ReadAsync(response)).GetProperty("id").GetGuid();
        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId, bounded));

        Assert.Equal(("Stuck", "server-error"), (
            await fixture.Database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'"),
            await fixture.Database.ScalarAsync<string>($"SELECT LastFailureCategory FROM CheckoutSagas WHERE OrderId = '{orderId}'")));
        Assert.False(await fixture.RunSagaAsync(orderId, bounded), "A stuck saga is never due again by itself.");
        Assert.Equal(2, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM CheckoutSagaAttempts WHERE OrderId = '{orderId}' AND Step = 'ReservingStock'"));
    }

    [Fact]
    public async Task TwoWorkersOnOneDatabase_NeverRunOneSagaTwice()
    {
        fixture.RequireAvailable();
        var shops = Enumerable.Range(0, 12).Select(_ => Shop.Open(fixture)).ToList();
        var orders = new List<(Shop Shop, Guid OrderId)>();
        foreach (var shop in shops)
        {
            fixture.Stubs.Inventory.FailNextCreate(StubFailure.Answer(HttpStatusCode.ServiceUnavailable));
            orders.Add((shop, (await shop.CheckoutAsync(HttpStatusCode.Accepted)).GetProperty("id").GetGuid()));
        }

        foreach (var (_, orderId) in orders)
        {
            await fixture.MakeDueAsync(orderId);
        }

        await using var second = fixture.CreateFactory();
        var counts = await Task.WhenAll(fixture.RunSagasAsync(owner: "worker-a"), fixture.RunSagasAsync(second, owner: "worker-b"));

        Assert.True(counts.Sum() >= orders.Count, $"Claimed {counts[0]} + {counts[1]}.");
        foreach (var (shop, orderId) in orders)
        {
            Assert.Equal("AwaitingPayment", await fixture.Database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'"));
            Assert.Equal(98, shop.Available());
        }
    }

    [Fact]
    public async Task ACartCompletionFailure_NeverBlocksTheOrder_AndIsRetriedAFewTimes()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        fixture.Stubs.Cart.FailNextCompletion(StubFailure.Answer(HttpStatusCode.ServiceUnavailable));

        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();

        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
        Assert.Equal(1, fixture.Stubs.Cart.ItemCount(shop.Customer));
        Assert.Equal("Pending", await fixture.Database.ScalarAsync<string>($"SELECT CartCompletion FROM CheckoutSagas WHERE OrderId = '{orderId}'"));

        await fixture.Database.ExecuteAsync($"UPDATE CheckoutSagas SET CartCompletionDueAt = DATEADD(SECOND, -1, SYSUTCDATETIME()), DueAt = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE OrderId = '{orderId}'");
        Assert.True(await fixture.RunSagaAsync(orderId));

        Assert.Equal("Done", await fixture.Database.ScalarAsync<string>($"SELECT CartCompletion FROM CheckoutSagas WHERE OrderId = '{orderId}'"));
        Assert.Equal(0, fixture.Stubs.Cart.ItemCount(shop.Customer));
        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
    }
}

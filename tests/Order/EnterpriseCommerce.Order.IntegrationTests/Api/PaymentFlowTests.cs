using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Order.UnitTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Order.IntegrationTests.Api;

/// <summary>
/// Payment and confirmation in Order (ADR-035, ORDER_API_CONTRACT.md section 6a) on real SQL Server: the customer's
/// request, the identical create at Payment, Payment's results through the real inbox store, the commit, confirmation,
/// declines, the deadline, cancellation during payment, and late or mismatching facts that never change an order.
/// </summary>
public sealed class PaymentFlowTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    [Fact]
    public async Task APaymentRequest_AsksPaymentForTheOrdersOwnTotal_WithTheIdenticalKeyedRequest()
    {
        fixture.RequireAvailable();
        var (shop, orderId) = await AwaitingAsync();
        var creates = fixture.Stubs.Payment.Creates;

        using var response = await PayAsync(shop, orderId);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var order = await OrderApiFixture.ReadAsync(response);
        var paymentId = fixture.Stubs.Payment.PaymentOf(orderId)!.Value;
        Assert.Equal(("AwaitingPayment", 3, paymentId), (order.GetProperty("status").GetString(), order.GetProperty("version").GetInt32(), order.GetProperty("payment").GetProperty("paymentId").GetGuid()));
        var dueAt = order.GetProperty("paymentDueAt").GetDateTimeOffset();
        Assert.Equal(dueAt.AddMinutes(-2), order.GetProperty("payment").GetProperty("payBy").GetDateTimeOffset());

        Assert.Equal(creates + 1, fixture.Stubs.Payment.Creates);
        var body = fixture.Stubs.Payment.Bodies.Last().RootElement;
        Assert.Equal((orderId, shop.Merchant, shop.Customer, 39.98m, "EUR", "sim-approve"), (
            body.GetProperty("orderId").GetGuid(),
            body.GetProperty("tenantId").GetGuid(),
            body.GetProperty("customerSubject").GetString(),
            body.GetProperty("amount").GetProperty("amount").GetDecimal(),
            body.GetProperty("amount").GetProperty("currency").GetString(),
            body.GetProperty("paymentMethod").GetString()));
        Assert.Equal("AwaitingPaymentResult", await SagaStateAsync(orderId));
        Assert.Equal($"order-{orderId:D}", await fixture.Database.ScalarAsync<string>($"SELECT IdempotencyKey FROM OrderPayments WHERE OrderId = '{orderId}'"));
    }

    [Fact]
    public async Task ARepeatedRequest_AnswersTheOrder_AndAnotherMethodIsRefused()
    {
        fixture.RequireAvailable();
        var (shop, orderId) = await AwaitingAsync();
        using (await PayAsync(shop, orderId))
        {
        }

        var creates = fixture.Stubs.Payment.Creates;

        using var again = await PayAsync(shop, orderId);
        using var other = await PayAsync(shop, orderId, "sim-decline");

        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        await OrderApiFixture.AssertProblemAsync(other, HttpStatusCode.Conflict, "payment-already-requested");
        Assert.Equal(creates, fixture.Stubs.Payment.Creates);
    }

    [Fact]
    public async Task AnInvalidMethod_AnotherCustomersOrder_AndAnUnpayableOrder_AreRefused()
    {
        fixture.RequireAvailable();
        var (shop, orderId) = await AwaitingAsync();
        var failedShop = Shop.Open(fixture, quantity: 5, stock: 1);
        var failedId = (await failedShop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();

        using var card = await PayAsync(shop, orderId, "4111 1111 1111 1111");
        using var intruder = await fixture.SendAsync(OrderApiFixture.NewCustomer(), HttpMethod.Post, $"/api/v1/orders/{orderId}/payment", new { paymentMethod = "sim-approve" });
        using var unpayable = await PayAsync(failedShop, failedId);
        using var extra = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/payment", new { paymentMethod = "sim-approve", amount = 1 });

        await OrderApiFixture.AssertProblemAsync(card, HttpStatusCode.BadRequest, "validation-failed");
        await OrderApiFixture.AssertProblemAsync(intruder, HttpStatusCode.NotFound, "order-not-found");
        var problem = await OrderApiFixture.AssertProblemAsync(unpayable, HttpStatusCode.Conflict, "order-not-payable");
        Assert.Equal("CheckoutFailed", problem.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, extra.StatusCode);
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OrderPayments WHERE OrderId = '{orderId}'"));
    }

    [Fact]
    public async Task AMatchingSuccess_CommitsTheStock_AndConfirmsTheOrder_Once()
    {
        fixture.RequireAvailable();
        var (shop, orderId, paymentId) = await PaidAsync();
        var success = Succeeded(shop, orderId, paymentId, 39.98m);

        Assert.Equal((InboxResult.Applied, "commit_started"), await ApplyAsync(success));
        Assert.Equal("CommittingReservation", await SagaStateAsync(orderId));
        Assert.True(await fixture.RunSagaAsync(orderId));

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal("Confirmed", order.GetProperty("status").GetString());
        Assert.Equal(["Pending", "AwaitingPayment", "Confirmed"], order.GetProperty("history").EnumerateArray().Select(change => change.GetProperty("status").GetString()));
        Assert.Equal("Committed", fixture.Stubs.Inventory.Find(shop.Merchant, shop.ReservationKey(orderId))!.Value.Status);
        Assert.Equal(98, shop.Available());
        var confirmed = await fixture.Database.ScalarAsync<string>($"SELECT Envelope FROM OutboxMessages WHERE EventType = 'OrderConfirmed' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'");
        EventSchemas.AssertValid(confirmed);
        Assert.Contains(paymentId.ToString("D"), confirmed, StringComparison.Ordinal);
        // The commit step of the saga worker caused it: the checkout's correlation ID as both (ORDER_EVENTS.md, metadata).
        var root = JsonDocument.Parse(confirmed).RootElement;
        Assert.Equal(root.GetProperty("correlationId").GetString(), root.GetProperty("causationId").GetString());

        // A redelivery, and a repeated commit: nothing changes again.
        Assert.Equal(InboxResult.Duplicate, (await ApplyAsync(success)).Result);
        Assert.Equal("no_op", (await ApplyAsync(Succeeded(shop, orderId, paymentId, 39.98m))).Effect);
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE EventType = 'OrderConfirmed' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'"));
    }

    [Theory]
    [InlineData(39.97, false)]
    [InlineData(39.98, true)]
    public async Task AMismatchingSuccess_NeverConfirmsAnything(decimal amount, bool otherPayment)
    {
        fixture.RequireAvailable();
        var (shop, orderId, paymentId) = await PaidAsync();

        var (result, effect) = await ApplyAsync(Succeeded(shop, orderId, otherPayment ? Guid.CreateVersion7() : paymentId, amount));

        Assert.Equal((InboxResult.Applied, "mismatch"), (result, effect));
        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
        Assert.Equal("AwaitingPaymentResult", await SagaStateAsync(orderId));
    }

    [Fact]
    public async Task ADecline_FailsTheCheckout_AndReleasesTheStock()
    {
        fixture.RequireAvailable();
        var (shop, orderId, paymentId) = await PaidAsync();

        Assert.Equal("checkout_failed", (await ApplyAsync(Failed(shop, orderId, paymentId, "Declined"))).Effect);
        Assert.True(await fixture.RunSagaAsync(orderId));

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal(("CheckoutFailed", "PaymentDeclined"), (order.GetProperty("status").GetString(), order.GetProperty("failureReason").GetString()));
        Assert.Equal(100, shop.Available());
        Assert.Equal("Completed", await SagaStateAsync(orderId));
    }

    [Fact]
    public async Task AFailureForAnotherReason_ExpiresTheOrder_ForPaymentToKnowItClosed()
    {
        fixture.RequireAvailable();
        var (shop, orderId, paymentId) = await PaidAsync();

        Assert.Equal("expired", (await ApplyAsync(Failed(shop, orderId, paymentId, "SomethingNew"))).Effect);

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal(("Expired", "PaymentWindowElapsed"), (order.GetProperty("status").GetString(), order.GetProperty("closedReason").GetString()));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE EventType = 'OrderExpired' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'"));
    }

    [Fact]
    public async Task ACancellationWhileThePaymentIsInFlight_ClosesTheOrder_AndALateSuccessChangesNothing()
    {
        fixture.RequireAvailable();
        var (shop, orderId, paymentId) = await PaidAsync();

        using var cancel = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel");
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);

        Assert.Equal("no_op", (await ApplyAsync(Succeeded(shop, orderId, paymentId, 39.98m))).Effect);
        Assert.True(await fixture.RunSagaAsync(orderId));
        Assert.Equal("Cancelled", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
        Assert.Equal(100, shop.Available());
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE EventType = 'OrderCancelled' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'"));
    }

    [Fact]
    public async Task OnceTheSuccessIsAccepted_TheOrderIsNoLongerCancellable()
    {
        fixture.RequireAvailable();
        var (shop, orderId, paymentId) = await PaidAsync();
        await ApplyAsync(Succeeded(shop, orderId, paymentId, 39.98m));

        using var cancel = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel");

        await OrderApiFixture.AssertProblemAsync(cancel, HttpStatusCode.Conflict, "order-not-cancellable");
    }

    [Fact]
    public async Task ACommitAfterTheReservationExpired_ExpiresTheOrder_InsteadOfConfirmingIt()
    {
        fixture.RequireAvailable();
        var (shop, orderId, paymentId) = await PaidAsync();
        await ApplyAsync(Succeeded(shop, orderId, paymentId, 39.98m));
        Assert.True(fixture.Stubs.Inventory.Expire(fixture.Stubs.Inventory.Find(shop.Merchant, shop.ReservationKey(orderId))!.Value.Id));

        Assert.True(await fixture.RunSagaAsync(orderId));

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal(("Expired", "ReservationExpired"), (order.GetProperty("status").GetString(), order.GetProperty("closedReason").GetString()));
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE EventType = 'OrderConfirmed' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'"));
    }

    [Fact]
    public async Task ACommitWithoutAnAnswer_IsRetried_AndTheRepeatConfirms()
    {
        fixture.RequireAvailable();
        var (shop, orderId, paymentId) = await PaidAsync();
        await ApplyAsync(Succeeded(shop, orderId, paymentId, 39.98m));
        fixture.Stubs.Inventory.FailNextCommit(new StubFailure(StubFault.TimeoutAfterApply));

        Assert.True(await fixture.RunSagaAsync(orderId));
        Assert.Equal("CommittingReservation", await SagaStateAsync(orderId));
        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));

        Assert.Equal("Confirmed", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task ALostCreateAnswer_IsRepeatedUnderTheSameKey_AndFindsTheSamePayment()
    {
        fixture.RequireAvailable();
        var (shop, orderId) = await AwaitingAsync();
        fixture.Stubs.Payment.FailNextCreate(new StubFailure(StubFault.TimeoutAfterApply));

        using (var response = await PayAsync(shop, orderId))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        Assert.Equal("RequestingPayment", await SagaStateAsync(orderId));
        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId));

        Assert.Equal("AwaitingPaymentResult", await SagaStateAsync(orderId));
        Assert.Equal(fixture.Stubs.Payment.PaymentOf(orderId), await fixture.Database.ScalarAsync<Guid>($"SELECT PaymentId FROM OrderPayments WHERE OrderId = '{orderId}'"));
        var bodies = fixture.Stubs.Payment.Bodies.Where(body => body.RootElement.GetProperty("orderId").GetGuid() == orderId).Select(body => body.RootElement.GetRawText()).ToList();
        Assert.Equal(2, bodies.Count);
        Assert.Equal(bodies[0], bodies[1]);
    }

    [Fact]
    public async Task ARefusedCreate_ExpiresTheOrder_AndReleasesTheStock()
    {
        fixture.RequireAvailable();
        var (shop, orderId) = await AwaitingAsync();
        fixture.Stubs.Payment.RefuseNextCreate("order-closed");

        using (await PayAsync(shop, orderId))
        {
        }

        // The inline step already ran the release that the expiry made due; a worker cycle finds nothing left.
        await fixture.RunSagaAsync(orderId);
        Assert.Equal("Expired", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
        Assert.Equal(100, shop.Available());
        Assert.Equal("Completed", await SagaStateAsync(orderId));
    }

    [Fact]
    public async Task TheDeadline_ExpiresAnOrderWhosePaymentNeverAnswered()
    {
        fixture.RequireAvailable();
        var (shop, orderId, _) = await PaidAsync();
        await fixture.Database.ExecuteAsync($"UPDATE Orders SET PaymentDueAt = DATEADD(MINUTE, -5, SYSUTCDATETIME()) WHERE Id = '{orderId}'");
        await fixture.MakeDueAsync(orderId);

        Assert.True(await fixture.RunSagaAsync(orderId));

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal(("Expired", "PaymentWindowElapsed"), (order.GetProperty("status").GetString(), order.GetProperty("closedReason").GetString()));
        Assert.Equal(100, shop.Available());
    }

    [Fact]
    public async Task AnotherTenantsResult_ChangesNothing_ButIsRecorded()
    {
        fixture.RequireAvailable();
        var (shop, orderId, paymentId) = await PaidAsync();
        var foreign = Succeeded(shop, orderId, paymentId, 39.98m);
        foreign["tenantId"] = Guid.CreateVersion7().ToString("D");

        Assert.Equal((InboxResult.Applied, "other_tenant"), await ApplyAsync(foreign));
        Assert.Equal("AwaitingPaymentResult", await SagaStateAsync(orderId));
    }

    private async Task<(Shop Shop, Guid OrderId)> AwaitingAsync()
    {
        var shop = Shop.Open(fixture);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        return (shop, orderId);
    }

    private async Task<(Shop Shop, Guid OrderId, Guid PaymentId)> PaidAsync()
    {
        var (shop, orderId) = await AwaitingAsync();
        using (var response = await PayAsync(shop, orderId))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        return (shop, orderId, fixture.Stubs.Payment.PaymentOf(orderId)!.Value);
    }

    private Task<HttpResponseMessage> PayAsync(Shop shop, Guid orderId, string method = "sim-approve") =>
        fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/payment", new { paymentMethod = method });

    private Task<string> SagaStateAsync(Guid orderId) => fixture.Database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{orderId}'");

    private static JsonObject Succeeded(Shop shop, Guid orderId, Guid paymentId, decimal amount) =>
        TestEvents.Envelope("payment", "PaymentSucceeded", 1, [1], paymentId, shop.Merchant, new JsonObject
        {
            ["orderId"] = orderId.ToString("D"),
            ["orderNumber"] = "EC-0000000042",
            ["amount"] = new JsonObject { ["amount"] = amount, ["currency"] = "EUR" },
            ["succeededAtUtc"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
            ["paymentVersion"] = 2,
        }, correlationId: "corr-payment-result");

    private static JsonObject Failed(Shop shop, Guid orderId, Guid paymentId, string reason) =>
        TestEvents.Envelope("payment", "PaymentFailed", 1, [1], paymentId, shop.Merchant, new JsonObject
        {
            ["orderId"] = orderId.ToString("D"),
            ["orderNumber"] = "EC-0000000042",
            ["reason"] = reason,
            ["paymentVersion"] = 2,
        }, correlationId: "corr-payment-result");

    /// <summary>Applies a Payment fact through the host's real inbox store and handler, as the <c>order.payments</c> consumer does.</summary>
    private async Task<(InboxResult Result, string Effect)> ApplyAsync(JsonObject envelope)
    {
        Assert.True(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(envelope.ToJsonString()), new Dictionary<string, string>(), out var read, out var failure), failure);
        var handler = fixture.Factory.Services.GetKeyedServices<IIntegrationEventHandler<OrderDbContext>>(OrderPaymentConsumer.Profile.Key).Single(candidate => candidate.EventType == read!.EventType);
        Assert.Null(handler.Validate(read!, 1));
        return await fixture.Factory.Services.GetRequiredService<SqlInboxStore<OrderDbContext>>().ApplyAsync(new ConsumedFact(read!, OrderPaymentConsumer.GroupId), handler, TestContext.Current.CancellationToken);
    }
}

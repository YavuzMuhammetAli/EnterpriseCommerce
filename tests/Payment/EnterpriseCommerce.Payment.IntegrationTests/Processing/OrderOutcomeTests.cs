using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Payment.IntegrationTests.Processing;

/// <summary>
/// The three order facts Payment consumes are distinguished, and only a closure refunds (ADR-035 sections 6 and 7,
/// ADR-036 section 5): <c>OrderConfirmed</c> keeps a success as <c>Succeeded</c>, <c>OrderCancelled</c> and
/// <c>OrderExpired</c> refund it exactly once, and the first applied outcome of an order is final, so a stale closure
/// can never refund a confirmed order. Each test runs through the real inbox store and handlers, the worker's step
/// runner and the simulator's ledger, and asserts the persisted state.
/// </summary>
public sealed class OrderOutcomeTests(PaymentApiFixture fixture) : IClassFixture<PaymentApiFixture>
{
    [Fact]
    public async Task ASuccessFollowedByOrderConfirmed_StaysSucceeded_AndIsNeverRefunded()
    {
        fixture.RequireAvailable();
        var (id, orderId) = await SucceededAsync();

        var (result, effect) = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Confirmed(orderId, id));
        await fixture.SettleAsync(id);

        Assert.Equal((InboxResult.Applied, "confirmed"), (result, effect));
        await AssertConfirmedAndNeverRefundedAsync(id);
    }

    [Fact]
    public async Task ADuplicateOrderConfirmed_NeverStartsARefund()
    {
        fixture.RequireAvailable();
        var (id, orderId) = await SucceededAsync();
        var confirmation = TestEvents.Confirmed(orderId, id);

        var first = await TestEvents.ApplyAsync(fixture.Factory, confirmation);
        var duplicate = await TestEvents.ApplyAsync(fixture.Factory, confirmation);
        var rowVersion = (byte[])(await fixture.PaymentRowAsync(id))["RowVersion"]!;

        // A redelivery of the same fact under another event ID passes the inbox, and the aggregate refuses it.
        var redelivery = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Confirmed(orderId, id));

        // Checked before the settle below, whose test helper touches the row: the redelivery never wrote it.
        Assert.Equal(rowVersion, (byte[])(await fixture.PaymentRowAsync(id))["RowVersion"]!);
        await fixture.SettleAsync(id);

        Assert.Equal((InboxResult.Applied, "confirmed"), (first.Result, first.Effect));
        Assert.Equal(InboxResult.Duplicate, duplicate.Result);
        Assert.Equal((InboxResult.Applied, "no_op"), (redelivery.Result, redelivery.Effect));
        await AssertConfirmedAndNeverRefundedAsync(id);
    }

    [Theory]
    [InlineData("OrderCancelled", "CustomerRequested")]
    [InlineData("OrderExpired", "PaymentWindowElapsed")]
    public async Task AClosureAfterASuccess_StartsExactlyOneRefund(string eventType, string reason)
    {
        fixture.RequireAvailable();
        var (id, orderId) = await SucceededAsync();
        var closure = TestEvents.Closed(eventType, orderId, reason: reason);

        var first = await TestEvents.ApplyAsync(fixture.Factory, closure);
        var duplicate = await TestEvents.ApplyAsync(fixture.Factory, closure);
        var redelivery = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed(eventType, orderId, reason: reason));
        var otherKind = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed(eventType == "OrderCancelled" ? "OrderExpired" : "OrderCancelled", orderId));
        await fixture.SettleAsync(id);

        Assert.Equal((InboxResult.Applied, "refund_started"), (first.Result, first.Effect));
        Assert.Equal(InboxResult.Duplicate, duplicate.Result);
        Assert.Equal(("no_op", "no_op"), (redelivery.Effect, otherKind.Effect));

        var row = await fixture.PaymentRowAsync(id);
        Assert.Equal(("Refunded", "Closed"), ((string)row["Status"]!, (string)row["OrderOutcome"]!));
        var refund = Assert.Single(await fixture.OperationsAsync(id), operation => (string)operation["Kind"]! == "Refund");
        Assert.Equal(($"refund-{id:D}-1", "Succeeded"), ((string)refund["IdempotencyKey"]!, (string)refund["Status"]!));
        var ledgerRefund = Assert.Single(await fixture.LedgerAsync(id), entry => (string)entry["Kind"]! == "Refund");
        Assert.Equal(59.97m, (decimal)ledgerRefund["Amount"]!);
        var transitions = await fixture.TransitionsAsync(id);
        Assert.Equal(["Initiated", "Succeeded", "RefundPending", "Refunded"], transitions.Select(transition => (string)transition["ToStatus"]!));
        Assert.Equal(closure["eventId"]!.GetValue<string>(), transitions[2]["CausationId"]);
    }

    [Theory]
    [InlineData("OrderCancelled")]
    [InlineData("OrderExpired")]
    public async Task AStaleClosureAfterTheConfirmation_NeverRefundsTheConfirmedOrder(string eventType)
    {
        fixture.RequireAvailable();
        var (id, orderId) = await SucceededAsync();
        Assert.Equal("confirmed", (await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Confirmed(orderId, id))).Effect);
        var rowVersion = (byte[])(await fixture.PaymentRowAsync(id))["RowVersion"]!;

        // Delivered after the confirmation: the confirmation is the order's applied outcome, and it is final.
        var stale = TestEvents.Closed(eventType, orderId);
        var (result, effect) = await TestEvents.ApplyAsync(fixture.Factory, stale);
        var otherKind = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed(eventType == "OrderCancelled" ? "OrderExpired" : "OrderCancelled", orderId));

        // Checked before the settle below, whose test helper touches the row: neither closure wrote it.
        Assert.Equal(rowVersion, (byte[])(await fixture.PaymentRowAsync(id))["RowVersion"]!);
        await fixture.SettleAsync(id);

        // Recorded as processed (it never comes back), with no effect on the payment.
        Assert.Equal((InboxResult.Applied, "no_op"), (result, effect));
        Assert.Equal("no_op", otherKind.Effect);
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @id", ("@id", Guid.Parse(stale["eventId"]!.GetValue<string>()))));
        Assert.Empty(await fixture.Database.RowsAsync("SELECT * FROM OrderClosures WHERE OrderId = @order", ("@order", orderId)));
        await AssertConfirmedAndNeverRefundedAsync(id);
    }

    private async Task<(Guid PaymentId, Guid OrderId)> SucceededAsync()
    {
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var id = await fixture.CreatePaymentAsync(body);
        Assert.Equal("Succeeded", await fixture.StatusAsync(id));
        return (id, (Guid)body["orderId"]!);
    }

    /// <summary>The persisted proof that a confirmed payment is untouched: no refund anywhere, and no work left.</summary>
    private async Task AssertConfirmedAndNeverRefundedAsync(Guid id)
    {
        var row = await fixture.PaymentRowAsync(id);
        Assert.Equal(("Succeeded", "Confirmed"), ((string)row["Status"]!, (string)row["OrderOutcome"]!));
        Assert.Null(row["NextAttemptAt"]);
        Assert.False(await fixture.RunPaymentAsync(id));
        Assert.Equal(["Charge"], (await fixture.OperationsAsync(id)).Select(operation => (string)operation["Kind"]!));
        Assert.Equal(["Charge"], (await fixture.LedgerAsync(id)).Select(entry => (string)entry["Kind"]!));
        Assert.Equal(["Initiated", "Succeeded"], (await fixture.TransitionsAsync(id)).Select(transition => (string)transition["ToStatus"]!));
        Assert.Equal(["PaymentSucceeded"], (await fixture.OutboxAsync(id)).Select(message => (string)message["EventType"]!));
    }
}

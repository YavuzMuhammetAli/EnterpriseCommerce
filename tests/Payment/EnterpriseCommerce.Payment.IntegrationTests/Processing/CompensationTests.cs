using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Domain.Payments;
using EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Payment.IntegrationTests.Processing;

/// <summary>
/// Order's closures and confirmations, late successes and refunds (ADR-035 sections 6 and 7, ADR-036 section 5),
/// through the real inbox store and handlers, the worker's step runner and the simulator's ledger.
/// </summary>
public sealed class CompensationTests(PaymentApiFixture fixture) : IClassFixture<PaymentApiFixture>
{
    [Fact]
    public async Task AClosureBeforeAnyPayment_IsRecorded_AndRefusesALaterCreate()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var orderId = (Guid)body["orderId"]!;

        var (result, effect) = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderCancelled", orderId));
        using var create = await fixture.CreateAsync(body);

        Assert.Equal((InboxResult.Applied, "closure_recorded"), (result, effect));
        await PaymentApiFixture.AssertProblemAsync(create, System.Net.HttpStatusCode.Conflict, "order-closed");
        var closure = Assert.Single(await fixture.Database.RowsAsync("SELECT * FROM OrderClosures WHERE OrderId = @order", ("@order", orderId)));
        Assert.Equal(("OrderCancelled", "CustomerRequested"), ((string)closure["EventType"]!, (string)closure["Reason"]!));
    }

    [Fact]
    public async Task AClosureOfASucceededPayment_IsRefunded_Once()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var id = await fixture.CreatePaymentAsync(body);
        Assert.Equal("Succeeded", await fixture.StatusAsync(id));

        var (_, effect) = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderExpired", (Guid)body["orderId"]!));
        Assert.Equal("refund_started", effect);
        Assert.Equal("RefundPending", await fixture.StatusAsync(id));
        await fixture.SettleAsync(id);

        Assert.Equal("Refunded", await fixture.StatusAsync(id));
        var ledger = await fixture.LedgerAsync(id);
        Assert.Equal(["Charge", "Refund"], ledger.Select(row => (string)row["Kind"]!));
        Assert.All(ledger, row => Assert.Equal("Succeeded", row["Result"]));
        Assert.Equal(59.97m, (decimal)ledger[1]["Amount"]!);
        Assert.Equal(["Initiated", "Succeeded", "RefundPending", "Refunded"], (await fixture.TransitionsAsync(id)).Select(row => (string)row["ToStatus"]!));
        Assert.Equal("OrderClosed", (await fixture.TransitionsAsync(id))[2]["Reason"]);

        // The charge stays a recorded success; only one event was published (a refund has no consumer yet).
        Assert.Equal("Succeeded", (await fixture.OperationsAsync(id)).Single(row => (string)row["Kind"]! == "Charge")["Status"]);
        Assert.Equal(["PaymentSucceeded"], (await fixture.OutboxAsync(id)).Select(row => (string)row["EventType"]!));
    }

    [Theory]
    [InlineData("sim-timeout-approve")]
    [InlineData("sim-delayed-approve")]
    public async Task ASuccessThatArrivesAfterTheOrderClosed_IsRefunded(string method)
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), method);
        var id = await fixture.CreatePaymentAsync(body);
        Assert.NotEqual("Succeeded", await fixture.StatusAsync(id));

        var (_, effect) = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderExpired", (Guid)body["orderId"]!));
        Assert.Equal("closure_recorded", effect);

        await Eventually.TrueAsync(
            async () =>
            {
                await fixture.SettleAsync(id, maxRuns: 3);
                return await fixture.StatusAsync(id) == "Refunded";
            },
            TimeSpan.FromSeconds(20),
            "the late success is refunded");

        var statuses = (await fixture.TransitionsAsync(id)).Select(row => (string)row["ToStatus"]!).ToList();
        Assert.Equal(["Succeeded", "RefundPending", "Refunded"], statuses[^3..]);
        Assert.Equal("Closed", (await fixture.PaymentRowAsync(id))["OrderOutcome"]);
        Assert.Equal(2, (await fixture.LedgerAsync(id)).Count);
    }

    [Fact]
    public async Task AClosureBeforeTheFirstSend_StopsTheCharge_WithoutCallingTheProvider()
    {
        fixture.RequireAvailable();
        var (paymentId, orderId) = await NeverSentAsync();

        var (_, effect) = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderCancelled", orderId));

        Assert.Equal("charge_stopped", effect);
        var row = await fixture.PaymentRowAsync(paymentId);
        Assert.Equal(("Failed", "OrderClosed"), ((string)row["Status"]!, (string)row["FailureReason"]!));
        Assert.Empty(await fixture.LedgerAsync(paymentId));
        Assert.Equal(0, (int)Assert.Single(await fixture.OperationsAsync(paymentId))["SendCount"]!);
        Assert.False(await fixture.RunPaymentAsync(paymentId));
    }

    [Fact]
    public async Task ADuplicateClosure_IsAppliedOnce_AndARedeliveryUnderAnotherIdChangesNothing()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var id = await fixture.CreatePaymentAsync(body);
        var closure = TestEvents.Closed("OrderExpired", (Guid)body["orderId"]!);

        var first = await TestEvents.ApplyAsync(fixture.Factory, closure);
        var duplicate = await TestEvents.ApplyAsync(fixture.Factory, closure);
        var other = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderCancelled", (Guid)body["orderId"]!));
        await fixture.SettleAsync(id);

        Assert.Equal((InboxResult.Applied, InboxResult.Duplicate, "no_op"), (first.Result, duplicate.Result, other.Effect));
        Assert.Single(await fixture.OperationsAsync(id), row => (string)row["Kind"]! == "Refund");
        Assert.Single(await fixture.LedgerAsync(id), row => (string)row["Kind"]! == "Refund");
        Assert.Equal("Refunded", await fixture.StatusAsync(id));
    }

    [Fact]
    public async Task AConfirmation_IsRecorded_AndOnlyForItsOwnPayment()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var orderId = (Guid)body["orderId"]!;
        var id = await fixture.CreatePaymentAsync(body);

        var mismatch = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Confirmed(orderId, Guid.CreateVersion7()));
        var otherTenant = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Confirmed(orderId, id, Guid.CreateVersion7()));
        Assert.Equal("Pending", (await fixture.PaymentRowAsync(id))["OrderOutcome"]);
        var confirmed = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Confirmed(orderId, id));

        Assert.Equal(("payment_mismatch", "other_tenant", "confirmed"), (mismatch.Effect, otherTenant.Effect, confirmed.Effect));
        var row = await fixture.PaymentRowAsync(id);
        Assert.Equal(("Succeeded", "Confirmed"), ((string)row["Status"]!, (string)row["OrderOutcome"]!));
        Assert.NotNull(row["CompletedAt"]);
    }

    [Fact]
    public async Task AnotherTenantsClosure_ChangesNothing_ButIsRecorded()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var id = await fixture.CreatePaymentAsync(body);

        var (result, effect) = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderExpired", (Guid)body["orderId"]!, Guid.CreateVersion7()));

        Assert.Equal((InboxResult.Applied, "other_tenant"), (result, effect));
        Assert.Equal(("Succeeded", "Pending"), ((string)(await fixture.PaymentRowAsync(id))["Status"]!, (string)(await fixture.PaymentRowAsync(id))["OrderOutcome"]!));
    }

    [Fact]
    public async Task ARefundThatFailsOnce_IsRetriedAsANewAttempt_AndSucceeds()
    {
        fixture.RequireAvailable();
        var id = await ClosedAfterSuccessAsync("sim-refund-fail-once");

        await fixture.SettleAsync(id);

        Assert.Equal("Refunded", await fixture.StatusAsync(id));
        var refunds = (await fixture.OperationsAsync(id)).Where(row => (string)row["Kind"]! == "Refund").ToList();
        Assert.Equal([("Failed", 1), ("Succeeded", 2)], refunds.Select(row => ((string)row["Status"]!, (int)row["Sequence"]!)));
        Assert.Equal([$"refund-{id:D}-1", $"refund-{id:D}-2"], refunds.Select(row => (string)row["IdempotencyKey"]!));
        Assert.Single(await fixture.LedgerAsync(id), row => (string)row["Kind"]! == "Refund" && (string)row["Result"]! == "Succeeded");
    }

    [Fact]
    public async Task ARefundWithALostAnswer_IsReconciled_WithoutASecondRefund()
    {
        fixture.RequireAvailable();
        var id = await ClosedAfterSuccessAsync("sim-refund-timeout");

        await fixture.SettleAsync(id);

        Assert.Equal("Refunded", await fixture.StatusAsync(id));
        var refund = Assert.Single(await fixture.OperationsAsync(id), row => (string)row["Kind"]! == "Refund");
        Assert.Equal((1, 1), ((int)refund["SendCount"]!, (int)refund["QueryCount"]!));
        Assert.Single(await fixture.LedgerAsync(id), row => (string)row["Kind"]! == "Refund");
    }

    [Fact]
    public async Task ARefundThatKeepsFailing_StopsForAnOperator_WhoseRequeueIsAuditedAndIdempotent()
    {
        fixture.RequireAvailable();
        var id = await ClosedAfterSuccessAsync("sim-refund-fail");

        await fixture.SettleAsync(id, maxRuns: 30);

        var stopped = await fixture.PaymentRowAsync(id);
        Assert.Equal(("RequiresIntervention", "RefundFailed", "RefundPending", (object?)null), ((string)stopped["Status"]!, (string)stopped["InterventionReason"]!, (string)stopped["ResumeStatus"]!, stopped["NextAttemptAt"]));
        Assert.Equal(5, (await fixture.OperationsAsync(id)).Count(row => (string)row["Kind"]! == "Refund"));
        Assert.Equal("Succeeded", (await fixture.OperationsAsync(id)).Single(row => (string)row["Kind"]! == "Charge")["Status"]);
        Assert.DoesNotContain(await fixture.TransitionsAsync(id), row => (string)row["ToStatus"]! == "Refunded");

        // The runbook's requeue (PAYMENT_OPERATIONS.md section 5), run twice: the second run changes nothing.
        Assert.Equal(1, await RequeueAsync(id, "operator-1"));
        Assert.Equal(0, await RequeueAsync(id, "operator-1"));

        var requeued = (await fixture.TransitionsAsync(id))[^1];
        Assert.Equal(("RequiresIntervention", "RefundPending", "OperatorRequeue", "operator-1"), ((string)requeued["FromStatus"]!, (string)requeued["ToStatus"]!, (string)requeued["Reason"]!, (string)requeued["CorrelationId"]!));
        Assert.Equal("RefundPending", await fixture.StatusAsync(id));

        // The worker resumes with a fresh round of refund attempts.
        await fixture.SettleAsync(id, maxRuns: 30);
        Assert.Equal(10, (await fixture.OperationsAsync(id)).Count(row => (string)row["Kind"]! == "Refund"));
        Assert.Equal("RequiresIntervention", await fixture.StatusAsync(id));
    }

    /// <summary>The runbook's requeue SQL, verbatim (PAYMENT_OPERATIONS.md section 5); returns the rows it requeued.</summary>
    private Task<int> RequeueAsync(Guid paymentId, string operatorName) =>
        fixture.Database.ScalarAsync<int>(PaymentRunbook.RequeueSql, ("@paymentId", paymentId), ("@operator", operatorName));

    private async Task<Guid> ClosedAfterSuccessAsync(string method)
    {
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), method);
        var id = await fixture.CreatePaymentAsync(body);
        Assert.Equal("Succeeded", await fixture.StatusAsync(id));
        Assert.Equal("refund_started", (await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderExpired", (Guid)body["orderId"]!))).Effect);
        return id;
    }

    /// <summary>A payment recorded but never sent, as if its create request died right after the commit.</summary>
    private async Task<(Guid PaymentId, Guid OrderId)> NeverSentAsync()
    {
        var gate = fixture.Factory.Services.GetRequiredService<IPaymentWriteGate>();
        var orderId = Guid.CreateVersion7();
        var paymentId = await gate.ExecuteAsync("test-create", (session, _) =>
        {
            var payment = OrderPayment.Create(
                new CreatePayment(
                    Guid.CreateVersion7(), orderId, TestEvents.Merchant, "EC-0000000042", PaymentApiFixture.NewCustomer(), 10m, "EUR",
                    session.Now.AddMinutes(10), "sim-approve", PaymentApiFixture.OrderClient, $"order-{orderId:D}", new byte[32], "corr-never-sent"),
                session.Now,
                "crashed-request",
                session.Now.AddMinutes(1));
            session.UseMessageMetadata(MessageMetadata.ForRequest("corr-never-sent")!);
            session.Add(payment);
            return Task.FromResult(WriteDecision.Commit(payment.Id));
        }, TestContext.Current.CancellationToken);
        return (paymentId, orderId);
    }
}

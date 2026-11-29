using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Checkout.EndToEndTests;

/// <summary>
/// The checkout with payment end to end (ADR-035): every scenario runs through the real hosts, their workers, relays
/// and consumers, and the real broker, and every assertion reads persisted state in both services' databases (and the
/// simulated provider's ledger), not only HTTP answers.
/// </summary>
public sealed class CheckoutPaymentScenarioTests(CheckoutFixture fixture) : IClassFixture<CheckoutFixture>
{
    [Fact]
    public async Task S01_ASuccessfulPayment_ConfirmsTheOrder_AndCommitsTheStock()
    {
        fixture.RequireAvailable();
        var (merchant, customer, orderId, variant) = await AwaitingAsync();

        using (var pay = await fixture.PayAsync(customer, orderId, "sim-approve"))
        {
            Assert.Equal(HttpStatusCode.Accepted, pay.StatusCode);
        }

        await fixture.WaitForOrderAsync(customer, orderId, "Confirmed");
        await fixture.WaitForPaymentAsync(orderId, "Succeeded");
        await CheckoutFixture.EventuallyAsync(
            async () => await CheckoutFixture.ScalarAsync<string>(fixture.PaymentDatabase, "SELECT OrderOutcome FROM Payments WHERE OrderId = @order", ("@order", orderId)) == "Confirmed",
            "Payment learns the confirmation");

        Assert.Equal("Committed", fixture.Stubs.Inventory.Find(merchant, $"order-{orderId:D}")!.Value.Status);
        Assert.Equal(98, fixture.Stubs.Inventory.Available(merchant, variant));
        var paymentId = (await fixture.OrderAsync(customer, orderId)).GetProperty("payment").GetProperty("paymentId").GetGuid();
        var payment = await fixture.PaymentAsync(customer, paymentId);
        Assert.Equal(("Succeeded", 39.98m), (payment.GetProperty("status").GetString(), payment.GetProperty("amount").GetProperty("amount").GetDecimal()));
        Assert.Equal(1, await LedgerChargesAsync(paymentId));
        Assert.Equal(1, await OrderEventsAsync(orderId, "OrderConfirmed"));
    }

    [Fact]
    public async Task S02_ADecline_FailsTheCheckout_AndReleasesTheStock()
    {
        fixture.RequireAvailable();
        var (merchant, customer, orderId, variant) = await AwaitingAsync();

        using (await fixture.PayAsync(customer, orderId, "sim-decline"))
        {
        }

        await fixture.WaitForOrderAsync(customer, orderId, "CheckoutFailed");
        await CheckoutFixture.EventuallyAsync(() => Task.FromResult(fixture.Stubs.Inventory.Available(merchant, variant) == 100), "the stock is released");
        Assert.Equal("PaymentDeclined", (await fixture.OrderAsync(customer, orderId)).GetProperty("failureReason").GetString());
        Assert.Equal("Failed", await fixture.PaymentStatusAsync(orderId));
        Assert.Equal("Released", fixture.Stubs.Inventory.Find(merchant, $"order-{orderId:D}")!.Value.Status);
    }

    [Theory]
    [InlineData("sim-timeout-approve", "Confirmed", "Succeeded")]
    [InlineData("sim-timeout-decline", "CheckoutFailed", "Failed")]
    public async Task S03_S04_AProviderTimeout_IsReconciled_ThenSettlesTheOrder(string method, string orderStatus, string paymentStatus)
    {
        fixture.RequireAvailable();
        var (_, customer, orderId, _) = await AwaitingAsync();

        using (await fixture.PayAsync(customer, orderId, method))
        {
        }

        await fixture.WaitForOrderAsync(customer, orderId, orderStatus);
        Assert.Equal(paymentStatus, await fixture.PaymentStatusAsync(orderId));
        var paymentId = await PaymentIdAsync(orderId);
        Assert.Contains("Unresolved", await StatusesAsync(paymentId));
        Assert.Equal(1, await LedgerChargesAsync(paymentId));
    }

    [Fact]
    public async Task S05_S13_RepeatedAndConcurrentPaymentRequests_CreateOnePayment()
    {
        fixture.RequireAvailable();
        var (_, customer, orderId, _) = await AwaitingAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => fixture.PayAsync(customer, orderId, "sim-approve")));
        using (var again = await fixture.PayAsync(customer, orderId, "sim-approve"))
        {
            Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        }

        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.Accepted, answer.StatusCode));
        await fixture.WaitForOrderAsync(customer, orderId, "Confirmed");
        Assert.Equal(1, await CheckoutFixture.ScalarAsync<int>(fixture.PaymentDatabase, "SELECT COUNT(*) FROM Payments WHERE OrderId = @order", ("@order", orderId)));
        Assert.Equal(1, await LedgerChargesAsync(await PaymentIdAsync(orderId)));
        foreach (var answer in answers)
        {
            answer.Dispose();
        }
    }

    [Fact]
    public async Task S06_S15_DuplicateAndReplayedEvents_ChangeNothingAgain()
    {
        fixture.RequireAvailable();
        var (_, customer, orderId, _) = await AwaitingAsync();
        using (await fixture.PayAsync(customer, orderId, "sim-approve"))
        {
        }

        await fixture.WaitForOrderAsync(customer, orderId, "Confirmed");
        var paymentId = await PaymentIdAsync(orderId);
        await CheckoutFixture.EventuallyAsync(async () => await PaymentRecordsAsync() > 0, "Payment consumed Order's events");

        // The broker redelivers every fact of both aggregates: a duplicate success, and a replayed confirmation.
        Assert.True(await fixture.RepublishAsync(fixture.PaymentEventsTopic, paymentId) >= 1);
        Assert.True(await fixture.RepublishAsync(fixture.OrderEventsTopic, orderId) >= 2);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.Equal("Confirmed", (await fixture.OrderAsync(customer, orderId)).GetProperty("status").GetString());
        Assert.Equal(1, await OrderEventsAsync(orderId, "OrderConfirmed"));
        Assert.Equal("Succeeded", await fixture.PaymentStatusAsync(orderId));
        Assert.Equal(1, await LedgerChargesAsync(paymentId));
        Assert.Equal(0, await CheckoutFixture.ScalarAsync<int>(fixture.PaymentDatabase, "SELECT COUNT(*) FROM ProviderOperations WHERE PaymentId = @id AND Kind = 'Refund'", ("@id", paymentId)));
    }

    [Fact]
    public async Task S07_S08_ASuccessAfterTheOrderExpired_IsRefunded_AndTheOrderStaysExpired()
    {
        fixture.RequireAvailable();
        var (merchant, customer, orderId, variant) = await AwaitingAsync();
        using (await fixture.PayAsync(customer, orderId, "sim-delayed-approve"))
        {
        }

        // The payment window ends while the provider's result is still pending.
        await ExpireWindowAsync(orderId);
        await fixture.WaitForOrderAsync(customer, orderId, "Expired");
        await CheckoutFixture.EventuallyAsync(() => Task.FromResult(fixture.Stubs.Inventory.Available(merchant, variant) == 100), "the stock is released");

        await fixture.WaitForPaymentAsync(orderId, "Refunded");
        var paymentId = await PaymentIdAsync(orderId);
        Assert.Equal(["Initiated", "Processing", "Succeeded", "RefundPending", "Refunded"], await StatusesAsync(paymentId));
        Assert.Equal(("Expired", "PaymentWindowElapsed"), ((await fixture.OrderAsync(customer, orderId)).GetProperty("status").GetString(), (await fixture.OrderAsync(customer, orderId)).GetProperty("closedReason").GetString()));
        Assert.Equal(0, await OrderEventsAsync(orderId, "OrderConfirmed"));
        Assert.Equal(1, await LedgerRefundsAsync(paymentId, "Succeeded"));
        Assert.Equal("Refunded", (await fixture.PaymentAsync(customer, paymentId)).GetProperty("refund").GetProperty("status").GetString());
    }

    [Fact]
    public async Task S09_S10_AReservationThatExpiredDuringPayment_ExpiresTheOrder_AndARefundFailureIsRetried()
    {
        fixture.RequireAvailable();
        var (merchant, customer, orderId, _) = await AwaitingAsync();

        // Inventory expires the reservation while the charge is still processing: the commit finds it expired.
        Assert.True(fixture.Stubs.Inventory.Expire(fixture.Stubs.Inventory.Find(merchant, $"order-{orderId:D}")!.Value.Id));
        using (await fixture.PayAsync(customer, orderId, "sim-refund-fail-once"))
        {
        }

        await fixture.WaitForOrderAsync(customer, orderId, "Expired");
        Assert.Equal("ReservationExpired", (await fixture.OrderAsync(customer, orderId)).GetProperty("closedReason").GetString());
        await fixture.WaitForPaymentAsync(orderId, "Refunded");

        var paymentId = await PaymentIdAsync(orderId);
        Assert.Equal(1, await LedgerRefundsAsync(paymentId, "Failed"));
        Assert.Equal(1, await LedgerRefundsAsync(paymentId, "Succeeded"));
        Assert.Equal(1, await LedgerChargesAsync(paymentId));
    }

    [Fact]
    public async Task S11_ACancellationDuringPayment_ClosesTheOrder_AndTheLateChargeIsRefunded()
    {
        fixture.RequireAvailable();
        var (merchant, customer, orderId, variant) = await AwaitingAsync();
        using (await fixture.PayAsync(customer, orderId, "sim-delayed-approve"))
        {
        }

        using (var cancel = await fixture.SendAsync(customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel"))
        {
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        }

        await fixture.WaitForPaymentAsync(orderId, "Refunded");
        Assert.Equal("Cancelled", (await fixture.OrderAsync(customer, orderId)).GetProperty("status").GetString());
        await CheckoutFixture.EventuallyAsync(() => Task.FromResult(fixture.Stubs.Inventory.Available(merchant, variant) == 100), "the stock is released");
        Assert.Equal(1, await LedgerRefundsAsync(await PaymentIdAsync(orderId), "Succeeded"));
    }

    [Fact]
    public async Task S12_ARestartOfPaymentDuringAnActivePayment_LosesNothing()
    {
        fixture.RequireAvailable();
        var (_, customer, orderId, _) = await AwaitingAsync();
        using (await fixture.PayAsync(customer, orderId, "sim-delayed-approve"))
        {
        }

        Assert.Equal("Processing", await fixture.PaymentStatusAsync(orderId));
        await fixture.RestartPaymentAsync();

        await fixture.WaitForOrderAsync(customer, orderId, "Confirmed");
        Assert.Equal(1, await LedgerChargesAsync(await PaymentIdAsync(orderId)));
    }

    [Fact]
    public async Task S14_AnOutOfOrderFailureAfterTheConfirmation_ChangesNothing()
    {
        fixture.RequireAvailable();
        var (merchant, customer, orderId, _) = await AwaitingAsync();
        using (await fixture.PayAsync(customer, orderId, "sim-approve"))
        {
        }

        await fixture.WaitForOrderAsync(customer, orderId, "Confirmed");
        var paymentId = await PaymentIdAsync(orderId);
        var failure = new JsonObject
        {
            ["eventId"] = Guid.CreateVersion7().ToString("D"),
            ["eventType"] = "PaymentFailed",
            ["eventVersion"] = 1,
            ["publishedVersions"] = new JsonArray(1),
            ["producer"] = "payment",
            ["aggregateId"] = paymentId.ToString("D"),
            ["tenantId"] = merchant.ToString("D"),
            ["occurredAtUtc"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
            ["correlationId"] = "corr-out-of-order",
            ["causationId"] = "corr-out-of-order",
            ["payload"] = new JsonObject { ["orderId"] = orderId.ToString("D"), ["orderNumber"] = "EC-0000000001", ["reason"] = "Declined", ["paymentVersion"] = 1 },
        };

        await fixture.PublishAsync(fixture.PaymentEventsTopic, merchant.ToString("D"), failure.ToJsonString());
        await CheckoutFixture.EventuallyAsync(
            async () => await CheckoutFixture.ScalarAsync<int>(fixture.OrderDatabase, "SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @id", ("@id", Guid.Parse(failure["eventId"]!.GetValue<string>()))) == 1,
            "Order applied the late fact");

        Assert.Equal("Confirmed", (await fixture.OrderAsync(customer, orderId)).GetProperty("status").GetString());
        Assert.Equal("Committed", fixture.Stubs.Inventory.Find(merchant, $"order-{orderId:D}")!.Value.Status);
    }

    [Fact]
    public async Task S16_APaymentStoppedForAnOperator_IsRecoveredByTheRunbookRequeue()
    {
        fixture.RequireAvailable();

        // One refund attempt per round: the first failure stops the payment for an operator.
        await fixture.RestartPaymentAsync(builder => builder.UseSetting("Payment:Processing:RefundMaxAttempts", "1"));
        try
        {
            var (merchant, customer, orderId, _) = await AwaitingAsync();
            Assert.True(fixture.Stubs.Inventory.Expire(fixture.Stubs.Inventory.Find(merchant, $"order-{orderId:D}")!.Value.Id));
            using (await fixture.PayAsync(customer, orderId, "sim-refund-fail-once"))
            {
            }

            await fixture.WaitForPaymentAsync(orderId, "RequiresIntervention");
            var paymentId = await PaymentIdAsync(orderId);
            Assert.Equal("RefundFailed", await CheckoutFixture.ScalarAsync<string>(fixture.PaymentDatabase, "SELECT InterventionReason FROM Payments WHERE Id = @id", ("@id", paymentId)));
            await CheckoutFixture.EventuallyAsync(
                async () =>
                {
                    using var client = fixture.Payment.CreateClient();
                    using var health = await client.GetAsync("/health/payments", TestContext.Current.CancellationToken);
                    return await health.Content.ReadAsStringAsync(TestContext.Current.CancellationToken) == "Degraded";
                },
                "the payments health check reports the intervention");

            // The operator requeues it (PAYMENT_OPERATIONS.md section 5); the second refund attempt succeeds.
            Assert.Equal(1, await CheckoutFixture.ScalarAsync<int>(fixture.PaymentDatabase, PaymentRunbook.RequeueSql, ("@paymentId", paymentId), ("@operator", "operator-e2e")));
            await fixture.WaitForPaymentAsync(orderId, "Refunded");
            Assert.Contains("OperatorRequeue", await ReasonsAsync(paymentId));
            Assert.Equal("Expired", (await fixture.OrderAsync(customer, orderId)).GetProperty("status").GetString());
        }
        finally
        {
            await fixture.RestartPaymentAsync();
        }
    }

    private async Task<(Guid Merchant, string Customer, Guid OrderId, Guid Variant)> AwaitingAsync()
    {
        var (merchant, customer, cartVersion, variant) = fixture.OpenShop();
        return (merchant, customer, await fixture.CheckoutAsync(customer, cartVersion), variant);
    }

    /// <summary>The order's payment window ends now: its reservation's deadline is moved into the past.</summary>
    private Task ExpireWindowAsync(Guid orderId) =>
        CheckoutFixture.ExecuteAsync(
            fixture.OrderDatabase,
            "UPDATE Orders SET PaymentDueAt = DATEADD(MINUTE, -5, SYSUTCDATETIME()) WHERE Id = @order; "
            + "UPDATE CheckoutSagas SET NextAttemptAt = DATEADD(SECOND, -1, SYSUTCDATETIME()), DueAt = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE OrderId = @order AND State = 'AwaitingPaymentResult';",
            ("@order", orderId));

    private async Task<Guid> PaymentIdAsync(Guid orderId) =>
        await CheckoutFixture.ScalarAsync<Guid>(fixture.PaymentDatabase, "SELECT Id FROM Payments WHERE OrderId = @order", ("@order", orderId));

    private async Task<List<string>> StatusesAsync(Guid paymentId) =>
        [.. (await CheckoutFixture.ScalarAsync<string>(fixture.PaymentDatabase, "SELECT STRING_AGG(ToStatus, ',') WITHIN GROUP (ORDER BY Version) FROM PaymentTransitions WHERE PaymentId = @id", ("@id", paymentId))).Split(',')];

    private async Task<string> ReasonsAsync(Guid paymentId) =>
        await CheckoutFixture.ScalarAsync<string>(fixture.PaymentDatabase, "SELECT STRING_AGG(ISNULL(Reason, ''), ',') FROM PaymentTransitions WHERE PaymentId = @id", ("@id", paymentId));

    private Task<int> LedgerChargesAsync(Guid paymentId) =>
        CheckoutFixture.ScalarAsync<int>(fixture.PaymentDatabase, "SELECT COUNT(*) FROM simulator.Operations WHERE IdempotencyKey = @key AND Kind = 'Charge'", ("@key", $"charge-{paymentId:D}"));

    private Task<int> LedgerRefundsAsync(Guid paymentId, string result) =>
        CheckoutFixture.ScalarAsync<int>(fixture.PaymentDatabase, "SELECT COUNT(*) FROM simulator.Operations WHERE ChargeKey = @key AND Kind = 'Refund' AND Result = @result", ("@key", $"charge-{paymentId:D}"), ("@result", result));

    private Task<int> OrderEventsAsync(Guid orderId, string eventType) =>
        CheckoutFixture.ScalarAsync<int>(fixture.OrderDatabase, "SELECT COUNT(*) FROM OutboxMessages WHERE EventType = @type AND JSON_VALUE(Envelope, '$.aggregateId') = @id", ("@type", eventType), ("@id", orderId.ToString("D")));

    private Task<int> PaymentRecordsAsync() =>
        CheckoutFixture.ScalarAsync<int>(fixture.PaymentDatabase, "SELECT COUNT(*) FROM ProcessedEvents");
}

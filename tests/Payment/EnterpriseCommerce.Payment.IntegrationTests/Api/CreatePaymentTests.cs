using System.Net;
using EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Payment.UnitTests.Infrastructure;

namespace EnterpriseCommerce.Payment.IntegrationTests.Api;

/// <summary>
/// The internal creation (PAYMENT_API_CONTRACT.md section 3, ADR-034 sections 5 and 6) against real SQL Server and the
/// simulator's ledger: every outcome is checked in the persisted payment, its operations, its history, its outbox and
/// the provider's books, not only in the HTTP answer.
/// </summary>
public sealed class CreatePaymentTests(PaymentApiFixture fixture) : IClassFixture<PaymentApiFixture>
{
    [Fact]
    public async Task AnApprovedCharge_SucceedsInline_WithOneChargeAndItsEvent()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());

        using var response = await fixture.CreateAsync(body, correlationId: "corr-create-1");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var payment = await PaymentApiFixture.ReadAsync(response);
        var id = payment.GetProperty("id").GetGuid();
        Assert.Equal(("Succeeded", 59.97m, "EUR"), (payment.GetProperty("status").GetString(), payment.GetProperty("amount").GetProperty("amount").GetDecimal(), payment.GetProperty("amount").GetProperty("currency").GetString()));
        Assert.Equal($"/api/v1/payments/{id:D}", response.Headers.Location?.OriginalString);
        Assert.DoesNotContain("sim-approve", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        var row = await fixture.PaymentRowAsync(id);
        Assert.Equal(("Succeeded", "Pending", 2, (object?)null), ((string)row["Status"]!, (string)row["OrderOutcome"]!, (int)row["Version"]!, row["NextAttemptAt"]));
        var charge = Assert.Single(await fixture.OperationsAsync(id));
        Assert.Equal(("Charge", "Succeeded", 1), ((string)charge["Kind"]!, (string)charge["Status"]!, (int)charge["SendCount"]!));
        var ledger = Assert.Single(await fixture.LedgerAsync(id));
        Assert.Equal((1, "Succeeded", charge["ProviderReference"]), ((int)ledger["CallCount"]!, (string)ledger["Result"]!, ledger["Reference"]));
        Assert.Equal(["Initiated", "Succeeded"], (await fixture.TransitionsAsync(id)).Select(transition => (string)transition["ToStatus"]!));
        Assert.All(await fixture.TransitionsAsync(id), transition => Assert.Equal("corr-create-1", transition["CorrelationId"]));
        var outbox = Assert.Single(await fixture.OutboxAsync(id));
        Assert.Equal("PaymentSucceeded", outbox["EventType"]);
        EventSchemas.AssertValid((string)outbox["Envelope"]!);
        Assert.Contains("corr-create-1", (string)outbox["Envelope"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARepeat_WithTheSameKeyAndBody_ReplaysWithoutASecondCharge()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var key = $"order-{Guid.NewGuid():D}";
        var id = await fixture.CreatePaymentAsync(body, key);

        using var repeat = await fixture.CreateAsync(body, key);

        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal(id, (await PaymentApiFixture.ReadAsync(repeat)).GetProperty("id").GetGuid());
        Assert.Equal(1, (int)Assert.Single(await fixture.LedgerAsync(id))["CallCount"]!);
        Assert.Single(await fixture.OutboxAsync(id));
        Assert.Equal(2, (int)(await fixture.PaymentRowAsync(id))["Version"]!);
    }

    [Fact]
    public async Task TheSameKey_WithAnotherBody_IsRefused_AndChangesNothing()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var key = $"order-{Guid.NewGuid():D}";
        var id = await fixture.CreatePaymentAsync(body, key);
        body["amount"] = new { amount = 1.00m, currency = "EUR" };

        using var reused = await fixture.CreateAsync(body, key);

        await PaymentApiFixture.AssertProblemAsync(reused, HttpStatusCode.UnprocessableEntity, "idempotency-key-reused");
        Assert.Equal(59.97m, (decimal)(await fixture.PaymentRowAsync(id))["Amount"]!);
    }

    [Fact]
    public async Task AnotherKeyForAnOrderWithAPayment_IsRefused_WithThePayment()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var id = await fixture.CreatePaymentAsync(body);

        using var second = await fixture.CreateAsync(body);

        var problem = await PaymentApiFixture.AssertProblemAsync(second, HttpStatusCode.Conflict, "payment-exists");
        Assert.Equal(id, problem.GetProperty("paymentId").GetGuid());
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Payments WHERE OrderId = @order", ("@order", (Guid)body["orderId"]!)));
    }

    [Fact]
    public async Task APastDeadline_IsRefused_AndStoresNothing()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), window: TimeSpan.FromSeconds(-1));

        using var response = await fixture.CreateAsync(body);

        await PaymentApiFixture.AssertProblemAsync(response, HttpStatusCode.Conflict, "payment-window-elapsed");
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Payments WHERE OrderId = @order", ("@order", (Guid)body["orderId"]!)));
    }

    [Fact]
    public async Task ARecordedClosure_RefusesTheCreate_AndStoresNothing()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        await fixture.Database.ExecuteAsync(
            "INSERT INTO OrderClosures (OrderId, TenantId, EventType, Reason, EventId, ClosedAt) VALUES (@order, @tenant, 'OrderCancelled', 'CustomerRequested', NEWID(), SYSUTCDATETIME())",
            ("@order", (Guid)body["orderId"]!),
            ("@tenant", (Guid)body["tenantId"]!));

        using var response = await fixture.CreateAsync(body);

        await PaymentApiFixture.AssertProblemAsync(response, HttpStatusCode.Conflict, "order-closed");
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Payments WHERE OrderId = @order", ("@order", (Guid)body["orderId"]!)));
    }

    public static TheoryData<string, object?> InvalidMembers() => new()
    {
        { "amount", new { amount = 10.001m, currency = "EUR" } },
        { "amount", new { amount = 0m, currency = "EUR" } },
        { "amount", new { amount = 10m, currency = "XXX" } },
        { "paymentMethod", "4111 1111 1111 1111" },
        { "paymentMethod", "Sim-Approve" },
        { "orderNumber", "42" },
        { "customerSubject", " padded " },
        { "orderId", Guid.Empty },
        { "payBy", DateTimeOffset.UtcNow.AddDays(3) },
    };

    [Theory]
    [MemberData(nameof(InvalidMembers))]
    public async Task AnInvalidMember_IsRefused_AndStoresNothing(string member, object? value)
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        body[member] = value;

        using var response = await fixture.CreateAsync(body);

        await PaymentApiFixture.AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Payments WHERE CustomerSubject = @subject", ("@subject", (string)body["customerSubject"]!)));
    }

    [Fact]
    public async Task AMissingKey_AnUnknownMember_AndMalformedJson_AreRefused()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());

        using var noKey = await fixture.SendWithTokenAsync(fixture.ServiceToken(), HttpMethod.Post, "/internal/v1/payments", body);
        await PaymentApiFixture.AssertProblemAsync(noKey, HttpStatusCode.BadRequest, "validation-failed");

        body["status"] = "Succeeded";
        using var unknown = await fixture.CreateAsync(body);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        using var malformed = await fixture.CreateAsync(new StringContent("{\"orderId\":", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [Fact]
    public async Task ADecline_FailsThePayment_WithItsEvent()
    {
        fixture.RequireAvailable();
        using var response = await fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), "sim-decline"));

        var payment = await PaymentApiFixture.ReadAsync(response);
        var id = payment.GetProperty("id").GetGuid();
        Assert.Equal(("Failed", "Declined"), (payment.GetProperty("status").GetString(), payment.GetProperty("failureReason").GetString()));
        Assert.Equal(("Failed", "Declined"), ((string)(await fixture.PaymentRowAsync(id))["Status"]!, (string)(await fixture.PaymentRowAsync(id))["FailureReason"]!));
        Assert.Equal("PaymentFailed", Assert.Single(await fixture.OutboxAsync(id))["EventType"]);
        Assert.Equal("card-declined", Assert.Single(await fixture.OperationsAsync(id))["FailureCode"]);
    }

    [Theory]
    [InlineData("sim-delayed-approve", "Succeeded")]
    [InlineData("sim-delayed-decline", "Failed")]
    public async Task ADelayedResult_IsPolled_UntilItIsKnown(string method, string expected)
    {
        fixture.RequireAvailable();
        using var response = await fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), method));
        var id = (await PaymentApiFixture.ReadAsync(response)).GetProperty("id").GetGuid();
        Assert.Equal("Processing", await fixture.StatusAsync(id));

        await Eventually.TrueAsync(
            async () =>
            {
                await fixture.SettleAsync(id, maxRuns: 1);
                return await fixture.StatusAsync(id) == expected;
            },
            TimeSpan.FromSeconds(20),
            $"the delayed payment becomes {expected}");

        Assert.Equal(1, (int)Assert.Single(await fixture.LedgerAsync(id))["CallCount"]!);
        Assert.Single(await fixture.OutboxAsync(id));
    }

    [Theory]
    [InlineData("sim-timeout-approve", "Succeeded", null)]
    [InlineData("sim-timeout-decline", "Failed", "Declined")]
    public async Task ATimeout_IsReconciledByKey_WithoutASecondCharge(string method, string expected, string? reason)
    {
        fixture.RequireAvailable();
        using var response = await fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), method));
        var id = (await PaymentApiFixture.ReadAsync(response)).GetProperty("id").GetGuid();
        Assert.Equal("Unresolved", await fixture.StatusAsync(id));
        Assert.Empty(await fixture.OutboxAsync(id));

        await fixture.SettleAsync(id);

        var row = await fixture.PaymentRowAsync(id);
        Assert.Equal((expected, reason), ((string)row["Status"]!, row["FailureReason"] as string));
        var charge = Assert.Single(await fixture.OperationsAsync(id));
        Assert.Equal((1, 1), ((int)charge["SendCount"]!, (int)charge["QueryCount"]!));
        Assert.Equal(1, (int)Assert.Single(await fixture.LedgerAsync(id))["CallCount"]!);
        Assert.Equal(["Initiated", "Unresolved", expected], (await fixture.TransitionsAsync(id)).Select(transition => (string)transition["ToStatus"]!));
    }

    [Fact]
    public async Task AnUnavailableProvider_IsRetriedUnderTheSameKey_UntilItAccepts()
    {
        fixture.RequireAvailable();
        using var response = await fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), "sim-unavailable-then-approve"));
        var id = (await PaymentApiFixture.ReadAsync(response)).GetProperty("id").GetGuid();
        Assert.Equal("Unresolved", await fixture.StatusAsync(id));

        await fixture.SettleAsync(id);

        Assert.Equal("Succeeded", await fixture.StatusAsync(id));
        var charge = Assert.Single(await fixture.OperationsAsync(id));
        Assert.True((int)charge["SendCount"]! >= 3, $"sent {charge["SendCount"]} times");
        var ledger = Assert.Single(await fixture.LedgerAsync(id));
        Assert.Equal((true, "Succeeded"), ((bool)ledger["Accepted"]!, (string)ledger["Result"]!));
    }

    [Fact]
    public async Task AProviderThatNeverAccepts_FailsOnlyAfterTheDeadlineAndTheSettleTime()
    {
        fixture.RequireAvailable();
        // The window must outlast the create itself: under full-suite load a create has waited more than
        // 10 s for its transaction, and Payment then correctly refuses it as payment-window-elapsed.
        using var response = await fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), "sim-unavailable", window: TimeSpan.FromSeconds(30)));
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var id = (await PaymentApiFixture.ReadAsync(response)).GetProperty("id").GetGuid();

        await Eventually.TrueAsync(
            async () =>
            {
                await fixture.SettleAsync(id, maxRuns: 2);
                return await fixture.StatusAsync(id) == "Failed";
            },
            TimeSpan.FromSeconds(120),
            "the never-accepted payment fails after its deadline");

        var row = await fixture.PaymentRowAsync(id);
        Assert.Equal("PaymentWindowElapsed", row["FailureReason"]);
        var charge = Assert.Single(await fixture.OperationsAsync(id));
        Assert.Equal("Abandoned", charge["Status"]);
        var lastSent = (DateTimeOffset)charge["LastSentAt"]!;
        Assert.True(lastSent < (DateTimeOffset)row["PayBy"]!, "No charge is sent at or after payBy.");
        Assert.True((DateTimeOffset)row["CompletedAt"]! >= lastSent.AddSeconds(1), "The failure waits for the settle time after the last send.");
        Assert.False((bool)Assert.Single(await fixture.LedgerAsync(id))["Accepted"]!);
        Assert.Equal("PaymentFailed", Assert.Single(await fixture.OutboxAsync(id))["EventType"]);
    }

    [Fact]
    public async Task AnUnknownMethodToken_IsDeclined_NeverCharged()
    {
        fixture.RequireAvailable();
        using var response = await fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), "sim-something-else"));

        var payment = await PaymentApiFixture.ReadAsync(response);
        Assert.Equal(("Failed", "Declined"), (payment.GetProperty("status").GetString(), payment.GetProperty("failureReason").GetString()));
        Assert.Equal("unknown-method", Assert.Single(await fixture.LedgerAsync(payment.GetProperty("id").GetGuid()))["Code"]);
    }
}

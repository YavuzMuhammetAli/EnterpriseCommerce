using System.Net;
using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Application.Payments;
using EnterpriseCommerce.Payment.Domain.Payments;
using EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Payment.IntegrationTests.Processing;

/// <summary>
/// Concurrency and recovery on real SQL Server (ADR-034 sections 6 and 7): duplicate and racing creates, the
/// create-closure race, leases across workers, and restarts at the worst moments. No in-memory lock exists; every
/// guarantee comes from unique indexes, row locks and leases.
/// </summary>
public sealed class ConcurrencyAndRecoveryTests(PaymentApiFixture fixture) : IClassFixture<PaymentApiFixture>
{
    [Fact]
    public async Task ConcurrentDuplicates_CreateOnePayment_AndOneCharge()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var key = $"order-{Guid.NewGuid():D}";

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => fixture.CreateAsync(body, key)));

        var bodies = await Task.WhenAll(responses.Select(async response => (response.StatusCode, Body: await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))));
        Assert.All(bodies, answer => Assert.True(answer.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK, $"{answer.StatusCode}: {answer.Body}"));
        var answers = bodies.Select(answer => (answer.StatusCode, Id: System.Text.Json.JsonDocument.Parse(answer.Body).RootElement.GetProperty("id").GetGuid())).ToList();
        Assert.Single(answers, answer => answer.StatusCode == HttpStatusCode.Created);
        var id = Assert.Single(answers.Select(answer => answer.Id).Distinct());
        Assert.Equal(1, (int)Assert.Single(await fixture.LedgerAsync(id))["CallCount"]!);
        Assert.Single(await fixture.OutboxAsync(id));
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task ConcurrentCreatesForOneOrder_WithDifferentKeys_LetExactlyOneWin()
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => fixture.CreateAsync(body)));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        Assert.All(responses.Where(response => response.StatusCode != HttpStatusCode.Created), response => Assert.Equal(HttpStatusCode.Conflict, response.StatusCode));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Payments WHERE OrderId = @order", ("@order", (Guid)body["orderId"]!)));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM simulator.Operations o JOIN ProviderOperations p ON p.IdempotencyKey = o.IdempotencyKey JOIN Payments x ON x.Id = p.PaymentId WHERE x.OrderId = @order",
            ("@order", (Guid)body["orderId"]!)));
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task ACreateRacingAClosure_NeverLeavesAKeptChargeForAClosedOrder()
    {
        fixture.RequireAvailable();
        for (var round = 0; round < 15; round++)
        {
            var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
            var orderId = (Guid)body["orderId"]!;

            var create = fixture.CreateAsync(body);
            var close = TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderCancelled", orderId));
            await Task.WhenAll(create, close);
            using var response = await create;

            var payments = await fixture.Database.RowsAsync("SELECT * FROM Payments WHERE OrderId = @order", ("@order", orderId));
            var closures = await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OrderClosures WHERE OrderId = @order", ("@order", orderId));
            if (response.StatusCode == HttpStatusCode.Created)
            {
                // The create won: the closure was applied to the payment, never only recorded beside it.
                var payment = Assert.Single(payments);
                Assert.Equal((0, "Closed"), (closures, (string)payment["OrderOutcome"]!));
                var id = (Guid)payment["Id"]!;
                await fixture.SettleAsync(id);
                Assert.Contains(await fixture.StatusAsync(id), new[] { "Failed", "Refunded" });
            }
            else
            {
                // The closure won: the create was refused and nothing was stored or charged.
                await PaymentApiFixture.AssertProblemAsync(response, HttpStatusCode.Conflict, "order-closed");
                Assert.Empty(payments);
                Assert.Equal(1, closures);
            }
        }
    }

    [Fact]
    public async Task TwoWorkers_ClaimDisjointPayments_AndAWorkerWithoutTheLease_ChangesNothing()
    {
        fixture.RequireAvailable();
        var ids = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            ids.Add(await fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), "sim-timeout-approve")));
        }

        foreach (var id in ids)
        {
            await fixture.MakeDueAsync(id);
        }

        var claims = await Task.WhenAll(fixture.ClaimAsync("worker-a"), fixture.ClaimAsync("worker-b"));
        var mine = claims.Select(claim => claim.Where(ids.Contains).ToHashSet()).ToArray();
        Assert.Empty(mine[0].Intersect(mine[1]));
        Assert.Equal(ids.Count, mine[0].Count + mine[1].Count);

        // A runner without the lease plans nothing and writes nothing.
        var held = mine[0].Count > 0 ? mine[0].First() : mine[1].First();
        var before = await fixture.PaymentRowAsync(held);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPaymentStepRunner>().RunAsync(held, "worker-c", TestContext.Current.CancellationToken);
        }

        var after = await fixture.PaymentRowAsync(held);
        Assert.Equal((before["Status"], before["Version"]), (after["Status"], after["Version"]));
        Assert.Equal(0, (int)Assert.Single(await fixture.OperationsAsync(held))["QueryCount"]!);
    }

    [Fact]
    public async Task ACrashAfterTheSend_IsReconciled_AndTheChargeIsNeverSentAgain()
    {
        fixture.RequireAvailable();

        // The process sent the charge (the provider recorded it), then died before it could write the answer.
        var (paymentId, chargeKey) = await SentThenCrashedAsync();
        await fixture.Database.ExecuteAsync(
            "INSERT INTO simulator.Operations (IdempotencyKey, Kind, Scenario, Amount, Currency, Accepted, Result, Reference, ResultVisibleAt, CallCount, CreatedAt, UpdatedAt) "
            + "VALUES (@key, 'Charge', 'sim-approve', 10, 'EUR', 1, 'Succeeded', 'sim_ch_crashed', SYSUTCDATETIME(), 1, SYSUTCDATETIME(), SYSUTCDATETIME())",
            ("@key", chargeKey));

        // Its lease expires; another instance claims the payment and reconciles it.
        await fixture.Database.ExecuteAsync("UPDATE Payments SET LeaseExpiresAt = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE Id = @id", ("@id", paymentId));
        await fixture.SettleAsync(paymentId);

        var row = await fixture.PaymentRowAsync(paymentId);
        Assert.Equal("Succeeded", row["Status"]);
        Assert.Equal(["Initiated", "Unresolved", "Succeeded"], (await fixture.TransitionsAsync(paymentId)).Select(transition => (string)transition["ToStatus"]!));
        Assert.Equal("AnswerLost", (await fixture.TransitionsAsync(paymentId))[1]["Reason"]);
        var charge = Assert.Single(await fixture.OperationsAsync(paymentId));
        Assert.Equal((1, "sim_ch_crashed"), ((int)charge["SendCount"]!, (string)charge["ProviderReference"]!));
        Assert.Equal(1, (int)Assert.Single(await fixture.LedgerAsync(paymentId))["CallCount"]!);
    }

    [Fact]
    public async Task AHostRestart_LosesNothing_AndAnotherHostFinishesThePayment()
    {
        fixture.RequireAvailable();
        var first = fixture.CreateFactory();
        using var created = await fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), "sim-delayed-approve"), factory: first);
        var id = (await PaymentApiFixture.ReadAsync(created)).GetProperty("id").GetGuid();
        Assert.Equal("Processing", await fixture.StatusAsync(id));
        await first.DisposeAsync();

        await using var second = fixture.CreateFactory();
        await Eventually.TrueAsync(
            async () =>
            {
                await fixture.MakeDueAsync(id);
                await fixture.RunPaymentAsync(id, second);
                return await fixture.StatusAsync(id) == "Succeeded";
            },
            TimeSpan.FromSeconds(20),
            "the second host finishes the payment");

        Assert.Equal(1, (int)Assert.Single(await fixture.LedgerAsync(id))["CallCount"]!);
    }

    private async Task<(Guid PaymentId, string ChargeKey)> SentThenCrashedAsync()
    {
        var gate = fixture.Factory.Services.GetRequiredService<IPaymentWriteGate>();
        var orderId = Guid.CreateVersion7();
        return await gate.ExecuteAsync("test-sent-then-crashed", (session, _) =>
        {
            var payment = OrderPayment.Create(
                new CreatePayment(
                    Guid.CreateVersion7(), orderId, TestEvents.Merchant, "EC-0000000042", PaymentApiFixture.NewCustomer(), 10m, "EUR",
                    session.Now.AddMinutes(10), "sim-approve", PaymentApiFixture.OrderClient, $"order-{orderId:D}", new byte[32], "corr-crash"),
                session.Now,
                "crashed-request",
                session.Now.AddMinutes(1));
            Assert.True(payment.MarkSending(payment.Charge, session.Now));
            session.UseMessageMetadata(MessageMetadata.ForRequest("corr-crash")!);
            session.Add(payment);
            return Task.FromResult(WriteDecision.Commit((payment.Id, payment.Charge.IdempotencyKey)));
        }, TestContext.Current.CancellationToken);
    }
}

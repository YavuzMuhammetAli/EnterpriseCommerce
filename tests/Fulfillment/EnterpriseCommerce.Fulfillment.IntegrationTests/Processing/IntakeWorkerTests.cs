using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Fulfillment.UnitTests.Infrastructure;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Processing;

/// <summary>
/// The intake worker against a real SQL Server and a stubbed Order (ADR-038 section 3): one cycle is run explicitly, so
/// every step is deterministic. Order's answers are the documented ones; the host's real token provider signs a real
/// <c>private_key_jwt</c> assertion for the stubbed token endpoint.
/// </summary>
public sealed class IntakeWorkerTests(FulfillmentApiFixture fixture) : IClassFixture<FulfillmentApiFixture>
{
    private static readonly Guid Tenant = TestEvents.Merchant;

    [Fact]
    public async Task AConfirmedOrder_BecomesOneFulfillment_AndOneFulfillmentCreated_WithTheEventsCausation()
    {
        fixture.RequireAvailable();
        var (orderId, confirmed) = await ConfirmAsync(correlationId: "corr-worker-1");
        fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, Tenant));

        await RunUntilAsync(orderId, "Fulfilled");

        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        var row = Assert.Single(await fixture.Database.RowsAsync("SELECT * FROM OutboxMessages WHERE Envelope LIKE '%' + CONVERT(varchar(36), @o) + '%'", ("@o", orderId)));
        Assert.Equal(("fulfillment.events", Tenant.ToString("D"), "FulfillmentCreated"), ((string)row["Topic"]!, (string)row["MessageKey"]!, (string)row["EventType"]!));
        var envelope = (string)row["Envelope"]!;
        EventSchemas.AssertValid(envelope);
        using var document = JsonDocument.Parse(envelope);
        Assert.Equal(("corr-worker-1", confirmed["eventId"]!.GetValue<string>(), Tenant.ToString("D")), (
            document.RootElement.GetProperty("correlationId").GetString(),
            document.RootElement.GetProperty("causationId").GetString(),
            document.RootElement.GetProperty("tenantId").GetString()));
        Assert.Equal(orderId.ToString("D"), document.RootElement.GetProperty("payload").GetProperty("orderId").GetString());

        // The call carried a bearer token and the intake's correlation; the token was asked for the snapshot scope only.
        var call = Assert.Single(fixture.Order.Calls, candidate => candidate.OrderId == orderId);
        Assert.Equal(("corr-worker-1", "Bearer"), (call.CorrelationId, call.Scheme));
        Assert.All(fixture.Order.TokenScopes, scope => Assert.Equal("svc.order.fulfillment-snapshots", scope));
    }

    [Theory]
    [InlineData("503")]
    [InlineData("401")]
    [InlineData("404-elsewhere")]
    [InlineData("unreachable")]
    public async Task WithoutAUsableAnswer_TheIntakeWaits_WithABackoff_AndIsNotRetriedBeforeItIsDue(string failure)
    {
        fixture.RequireAvailable();
        var (orderId, _) = await ConfirmAsync();
        switch (failure)
        {
            case "503": fixture.Order.Status(orderId, HttpStatusCode.ServiceUnavailable); break;
            case "401": fixture.Order.Status(orderId, HttpStatusCode.Unauthorized); break;
            case "404-elsewhere": fixture.Order.Status(orderId, HttpStatusCode.NotFound); break; // a 404 that is not Order's problem document: a wrong address
            default: fixture.Order.DropNext(orderId); break;
        }

        await RunUntilAsync(orderId, "AwaitingSnapshot", calls: 1);

        var row = Assert.Single(await Intake(orderId));
        Assert.Equal(("AwaitingSnapshot", 1, "snapshot_unavailable"), ((string)row["State"]!, (int)row["Attempts"]!, (string)row["LastError"]!));
        Assert.True((DateTimeOffset)row["NextAttemptAt"]! > DateTimeOffset.UtcNow, "The next attempt is scheduled in the future.");
        Assert.Null(row["LeaseUntil"]);
        Assert.Empty(await fixture.Database.RowsAsync("SELECT 1 FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));

        // Not due: another cycle does not call Order again. (A 401 is retried once at once with a renewed token, so it made two calls.)
        var calls = fixture.Order.CallsOf(orderId);
        Assert.Equal(failure == "401" ? 2 : 1, calls);
        await fixture.RunIntakesAsync();
        Assert.Equal(calls, fixture.Order.CallsOf(orderId));
    }

    [Fact]
    public async Task TheIntake_IsRetriedAfterAnOutage_WithoutAnyOperator()
    {
        fixture.RequireAvailable();
        var (orderId, _) = await ConfirmAsync();
        fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, Tenant));
        fixture.Order.FailNext(orderId, HttpStatusCode.BadGateway);
        await RunUntilAsync(orderId, "AwaitingSnapshot", calls: 1);

        await fixture.Database.ExecuteAsync("UPDATE OrderIntakes SET NextAttemptAt = TODATETIMEOFFSET(SYSUTCDATETIME(), 0) WHERE OrderId = @o", ("@o", orderId));
        await RunUntilAsync(orderId, "Fulfilled");

        Assert.Equal(2, fixture.Order.CallsOf(orderId));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
    }

    [Theory]
    [InlineData(404, "order-not-found", "order_not_found")]
    [InlineData(409, "order-not-confirmed", "order_not_confirmed")]
    public async Task ADocumentedRefusal_RejectsTheIntake_AndItIsNotRetried(int status, string problem, string code)
    {
        fixture.RequireAvailable();
        var (orderId, _) = await ConfirmAsync();
        fixture.Order.Problem(orderId, (HttpStatusCode)status, problem);

        await RunUntilAsync(orderId, "Rejected");
        await fixture.RunIntakesAsync();

        Assert.Equal(code, (string)Assert.Single(await Intake(orderId))["LastError"]!);
        Assert.Equal(1, fixture.Order.CallsOf(orderId));
        Assert.Empty(await fixture.Database.RowsAsync("SELECT 1 FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        Assert.Contains(fixture.Logs.Events, logEvent => logEvent.Level == Serilog.Events.LogEventLevel.Error && logEvent.Properties.TryGetValue("OrderId", out var id) && id.ToString().Contains(orderId.ToString("D"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASnapshotOfAnotherTenant_RejectsTheIntake_AndCreatesNothing()
    {
        fixture.RequireAvailable();
        var (orderId, _) = await ConfirmAsync();
        fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, Guid.Parse("0193b6a0-22aa-7bbb-8ccc-0d0e0f101112")));

        await RunUntilAsync(orderId, "Rejected");

        Assert.Equal("tenant_mismatch", (string)Assert.Single(await Intake(orderId))["LastError"]!);
        Assert.Empty(await fixture.Database.RowsAsync("SELECT 1 FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
    }

    [Theory]
    [InlineData("another-order", "order_mismatch")]
    [InlineData("no-lines", "invalid_snapshot")]
    [InlineData("wrong-shape", "invalid_snapshot")]
    public async Task AnInvalidSnapshot_RejectsTheIntake(string defect, string code)
    {
        fixture.RequireAvailable();
        var (orderId, _) = await ConfirmAsync();
        var body = StubOrder.SnapshotBody(orderId, Tenant);
        switch (defect)
        {
            case "another-order": body["orderId"] = Guid.CreateVersion7().ToString("D"); break;
            case "no-lines": body["lines"] = new JsonArray(); break;
            default: body["lines"] = "none"; break;
        }

        fixture.Order.Confirmed(orderId, body);
        await RunUntilAsync(orderId, "Rejected");

        Assert.Equal(code, (string)Assert.Single(await Intake(orderId))["LastError"]!);
        Assert.Empty(await fixture.Database.RowsAsync("SELECT 1 FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
    }

    [Fact]
    public async Task AClosureDuringTheCall_WinsAtTheFinalRelock_AndTheSnapshotIsDiscarded()
    {
        fixture.RequireAvailable();
        var (orderId, _) = await ConfirmAsync();
        fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, Tenant));
        fixture.Order.WhileCalling = async id =>
        {
            if (id == orderId)
            {
                await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderCancelled", orderId));
            }
        };

        try
        {
            await RunUntilAsync(orderId, "Closed");
        }
        finally
        {
            fixture.Order.WhileCalling = null;
        }

        Assert.Empty(await fixture.Database.RowsAsync("SELECT 1 FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        Assert.Empty(await fixture.Database.RowsAsync("SELECT 1 FROM OutboxMessages WHERE Envelope LIKE '%' + CONVERT(varchar(36), @o) + '%'", ("@o", orderId)));
    }

    [Fact]
    public async Task TwoWorkers_NeverProcessTheSameIntakeTwice_AndEveryIntakeIsFulfilledOnce()
    {
        fixture.RequireAvailable();
        const int Orders = 12;
        var ids = new List<Guid>();
        for (var i = 0; i < Orders; i++)
        {
            var (orderId, _) = await ConfirmAsync();
            fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, Tenant));
            ids.Add(orderId);
        }

        // Order answers slowly, so the two workers overlap: READPAST makes each skip what the other has leased.
        fixture.Order.WhileCalling = _ => Task.Delay(100, TestContext.Current.CancellationToken);
        await using var second = fixture.CreateFactory();
        try
        {
            var claimed = await Task.WhenAll(fixture.RunIntakesAsync(), fixture.RunIntakesAsync(second), fixture.RunIntakesAsync(), fixture.RunIntakesAsync(second));
            Assert.True(claimed.Sum() >= Orders, $"Every due intake was claimed ({claimed.Sum()} of at least {Orders}).");
        }
        finally
        {
            fixture.Order.WhileCalling = null;
        }

        foreach (var orderId in ids)
        {
            Assert.Equal(1, fixture.Order.CallsOf(orderId));
            Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
            Assert.Equal("Fulfilled", (string)Assert.Single(await Intake(orderId))["State"]!);
        }
    }

    [Fact]
    public async Task ARequeue_ByTheRunbook_ReturnsARejectedIntakeToTheQueue_AndNeverReopensAClosedOne()
    {
        fixture.RequireAvailable();
        var (rejected, _) = await ConfirmAsync();
        fixture.Order.Problem(rejected, HttpStatusCode.NotFound, "order-not-found");
        await RunUntilAsync(rejected, "Rejected");
        var (closed, _) = await ConfirmAsync();
        await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Closed("OrderExpired", closed));
        var (waiting, _) = await ConfirmAsync();

        // Only the rejected one changes: the closed and the merely waiting ones are not touched.
        Assert.Equal(1, await Requeue(rejected));
        Assert.Equal(0, await Requeue(closed));
        Assert.Equal(0, await Requeue(waiting));
        Assert.Equal(0, await Requeue(rejected));
        var row = Assert.Single(await Intake(rejected));
        Assert.Equal(("AwaitingSnapshot", 0, "requeued:operator-1"), ((string)row["State"]!, (int)row["Attempts"]!, (string)row["LastError"]!));
        Assert.Equal("Closed", (string)Assert.Single(await Intake(closed))["State"]!);

        // The next cycle picks it up and, with Order now answering, creates the fulfillment.
        fixture.Order.Confirmed(rejected, StubOrder.SnapshotBody(rejected, Tenant));
        await RunUntilAsync(rejected, "Fulfilled");
        Assert.Equal(2, fixture.Order.CallsOf(rejected));
    }

    [Fact]
    public async Task TheIntakeHealth_IsDegraded_WhenTheWorkerIsOff_AndNeverPartOfReadiness()
    {
        fixture.RequireAvailable();
        using var client = fixture.Factory.CreateClient();

        using var intake = await client.GetAsync("/health/intake", TestContext.Current.CancellationToken);
        using var ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);

        Assert.Equal((HttpStatusCode.OK, "Degraded"), (intake.StatusCode, await intake.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));
        Assert.Equal((HttpStatusCode.OK, "Healthy"), (ready.StatusCode, await ready.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task TheHostedWorker_FulfillsIntakes_OnItsOwn_AndTheHealthFollowsTheOldestWaitingIntake()
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateFactory(configure: builder =>
        {
            builder.UseSetting("Fulfillment:Intake:Enabled", "true");
            builder.UseSetting("Fulfillment:Intake:PollInterval", "00:00:00.100");
            builder.UseSetting("Fulfillment:Intake:BacklogInterval", "00:00:01");
            builder.UseSetting("Fulfillment:Intake:StaleAfter", "00:01:00");
        });
        using var client = factory.CreateClient();

        // A healthy worker with nothing old waiting.
        await Eventually.TrueAsync(async () => await HealthAsync(client) == "Healthy", TimeSpan.FromSeconds(30), "the worker completed a cycle");
        var (fulfilled, _) = await ConfirmAsync(factory);
        fixture.Order.Confirmed(fulfilled, StubOrder.SnapshotBody(fulfilled, Tenant));
        await Eventually.TrueAsync(async () => (string)(await Intake(fulfilled)).Single()["State"]! == "Fulfilled", TimeSpan.FromSeconds(30), "the hosted worker fulfilled the intake");

        // An intake that has waited past the threshold (Order is down) makes it Degraded, though the worker is fine.
        var (waiting, _) = await ConfirmAsync(factory);
        fixture.Order.Status(waiting, HttpStatusCode.ServiceUnavailable);
        await fixture.Database.ExecuteAsync("UPDATE OrderIntakes SET CreatedAt = DATEADD(MINUTE, -30, CreatedAt) WHERE OrderId = @o", ("@o", waiting));
        await Eventually.TrueAsync(async () => await HealthAsync(client) == "Degraded", TimeSpan.FromSeconds(30), "the stale intake is reported");

        // It recovers on its own when Order does.
        fixture.Order.Confirmed(waiting, StubOrder.SnapshotBody(waiting, Tenant));
        await fixture.Database.ExecuteAsync("UPDATE OrderIntakes SET NextAttemptAt = TODATETIMEOFFSET(SYSUTCDATETIME(), 0) WHERE OrderId = @o AND State = 'AwaitingSnapshot'", ("@o", waiting));
        await Eventually.TrueAsync(async () => await HealthAsync(client) == "Healthy", TimeSpan.FromSeconds(30), "the backlog drained");
        Assert.Equal("Fulfilled", (string)Assert.Single(await Intake(waiting))["State"]!);
    }

    private static async Task<string> HealthAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/health/intake", TestContext.Current.CancellationToken);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private async Task<(Guid OrderId, JsonObject Confirmed)> ConfirmAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>? factory = null, string correlationId = "corr-worker")
    {
        var orderId = Guid.CreateVersion7();
        var confirmed = TestEvents.Confirmed(orderId, Tenant, correlationId: correlationId);
        var (_, effect) = await TestEvents.ApplyAsync(factory ?? fixture.Factory, confirmed);
        Assert.Equal("intake_created", effect);
        return (orderId, confirmed);
    }

    /// <summary>Runs worker cycles until the intake reaches the state (and Order was called at least <paramref name="calls"/> times).</summary>
    private async Task RunUntilAsync(Guid orderId, string state, int calls = 0)
    {
        await Eventually.TrueAsync(
            async () =>
            {
                await fixture.RunIntakesAsync();
                return (string)(await Intake(orderId)).Single()["State"]! == state && fixture.Order.CallsOf(orderId) >= calls;
            },
            TimeSpan.FromSeconds(30),
            $"the intake reaches {state}");
    }

    private Task<List<Dictionary<string, object?>>> Intake(Guid orderId) =>
        fixture.Database.RowsAsync("SELECT * FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId));

    private Task<int> Requeue(Guid orderId) =>
        fixture.Database.ScalarAsync<int>(FulfillmentRunbook.RequeueSql, ("@orderId", orderId), ("@operator", "operator-1"));
}

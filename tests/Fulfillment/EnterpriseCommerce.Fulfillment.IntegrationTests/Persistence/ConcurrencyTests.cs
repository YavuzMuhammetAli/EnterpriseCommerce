using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using EnterpriseCommerce.Fulfillment.Application.Intakes;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Persistence;

/// <summary>
/// Races on a real SQL Server, through the real write gate: the row locks serialize the writers of one fulfillment, and
/// the loser decides under the lock (ADR-037 section 8).
/// </summary>
public sealed class ConcurrencyTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private const int Rounds = 6;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static EntityTagPrecondition Tag(int version) => EntityTagPrecondition.ForVersion(version);

    private static async Task<T[]> RaceAsync<T>(params Func<Task<T>>[] contenders)
    {
        var start = new TaskCompletionSource();
        var tasks = contenders.Select(async contender =>
        {
            await start.Task;
            return await contender();
        }).ToArray();
        start.SetResult();
        return await Task.WhenAll(tasks);
    }

    private static Task RaceAllAsync(params Func<Task>[] contenders) =>
        RaceAsync([.. contenders.Select(contender => (Func<Task<int>>)(async () =>
        {
            await contender();
            return 0;
        }))]);

    private Task<int> CountAsync(string table, Guid fulfillmentId, string? action = null) =>
        database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM {table} WHERE FulfillmentId = @id" + (action is null ? string.Empty : " AND [Action] = @a"),
            action is null ? [("@id", fulfillmentId)] : [("@id", fulfillmentId), ("@a", action)]);

    private Task<int> EventsAsync(string eventType, Guid fulfillmentId) =>
        database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM OutboxMessages WHERE EventType = @t AND Envelope LIKE '%' + CAST(@id AS varchar(40)) + '%'",
            ("@t", eventType), ("@id", fulfillmentId));

    [Fact]
    public async Task ConcurrentPacking_OneChangesIt_TheOtherSeesTheRepeat_ExactlyOneHistoryRow()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);

        for (var round = 0; round < Rounds; round++)
        {
            var seeded = await harness.SeedAtAsync(FulfillmentStatus.Preparing);

            var results = await RaceAsync(
                () => harness.Commands.MarkPackedAsync(harness.Caller, Seed.TenantA, seeded.Id, Tag(seeded.Version), Token),
                () => harness.Commands.MarkPackedAsync(harness.Caller, Seed.TenantA, seeded.Id, Tag(seeded.Version), Token));

            Assert.All(results, result => Assert.Equal(CommandStatus.Ok, result.Status));
            Assert.All(results, result => Assert.Equal("Packed", result.Value!.Status));
            Assert.Equal(1, await CountAsync("FulfillmentTransitions", seeded.Id, "MarkPacked"));
            Assert.Equal(seeded.Version + 1, await database.ScalarAsync<int>("SELECT Version FROM Fulfillments WHERE Id = @id", ("@id", seeded.Id)));
        }
    }

    [Fact]
    public async Task ConcurrentDispatch_ExactlyOneHistoryRowAndOneEvent_BothAnswerOk()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);

        for (var round = 0; round < Rounds; round++)
        {
            var seeded = await harness.SeedAtAsync(FulfillmentStatus.Packed);

            var results = await RaceAsync(
                () => harness.Commands.DispatchAsync(harness.Caller, Seed.TenantA, seeded.Id, Tag(seeded.Version), Token),
                () => harness.Commands.DispatchAsync(harness.Caller, Seed.TenantA, seeded.Id, Tag(seeded.Version), Token),
                () => harness.Commands.DispatchAsync(harness.Caller, Seed.TenantA, seeded.Id, Tag(seeded.Version), Token));

            Assert.All(results, result => Assert.Equal(CommandStatus.Ok, result.Status));
            Assert.Equal(1, await CountAsync("FulfillmentTransitions", seeded.Id, "Dispatch"));
            Assert.Equal(1, await EventsAsync("ShipmentDispatched", seeded.Id));
            Assert.Equal(seeded.Version + 1, await database.ScalarAsync<int>("SELECT Version FROM Fulfillments WHERE Id = @id", ("@id", seeded.Id)));
        }
    }

    [Fact]
    public async Task ADispatchRacingATrackingUpdate_OneWins_TheOtherIsStale412()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);

        for (var round = 0; round < Rounds; round++)
        {
            var seeded = await harness.SeedAtAsync(FulfillmentStatus.Packed);

            var results = await RaceAsync(
                () => harness.Commands.DispatchAsync(harness.Caller, Seed.TenantA, seeded.Id, Tag(seeded.Version), Token),
                () => harness.Commands.UpdateTrackingAsync(harness.Caller, Seed.TenantA, seeded.Id, "RACE-1", Tag(seeded.Version), Token));

            Assert.Equal(1, results.Count(result => result.Status == CommandStatus.Ok));
            Assert.Equal(1, results.Count(result => result.Status == CommandStatus.PreconditionFailed));
            Assert.Equal(seeded.Version + 1, await database.ScalarAsync<int>("SELECT Version FROM Fulfillments WHERE Id = @id", ("@id", seeded.Id)));
        }
    }

    [Fact]
    public async Task DuplicateCommands_AfterASuccess_AnswerOkWithoutAnotherChangeOrEvent()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var seeded = await harness.SeedAtAsync(FulfillmentStatus.Packed);
        var tag = Tag(seeded.Version);

        var first = await harness.Commands.DispatchAsync(harness.Caller, Seed.TenantA, seeded.Id, tag, Token);
        var lostAnswerRetry = await harness.Commands.DispatchAsync(harness.Caller, Seed.TenantA, seeded.Id, tag, Token);
        var current = await harness.Commands.DispatchAsync(harness.Caller, Seed.TenantA, seeded.Id, Tag(first.Value!.Version), Token);
        var malformed = await harness.Commands.DispatchAsync(harness.Caller, Seed.TenantA, seeded.Id, EntityTagPrecondition.Malformed, Token);

        Assert.Equal([CommandStatus.Ok, CommandStatus.Ok, CommandStatus.Ok, CommandStatus.PreconditionFailed], [first.Status, lostAnswerRetry.Status, current.Status, malformed.Status]);
        Assert.Equal(1, await EventsAsync("ShipmentDispatched", seeded.Id));
        Assert.Equal(1, await CountAsync("FulfillmentTransitions", seeded.Id, "Dispatch"));
        Assert.Equal(seeded.Version + 1, await database.ScalarAsync<int>("SELECT Version FROM Fulfillments WHERE Id = @id", ("@id", seeded.Id)));
    }

    [Fact]
    public async Task TheFullLifecycle_RunsThroughTheCommandsAndTheDatabase_WithTheEventsOfTheDesign()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var seeded = await harness.SeedAtAsync(FulfillmentStatus.Pending);
        var id = seeded.Id;
        var version = seeded.Version;
        var caller = harness.Caller;

        var started = await harness.Commands.StartPreparationAsync(caller, Seed.TenantA, id, Tag(version), Token);
        var packed = await harness.Commands.MarkPackedAsync(caller, Seed.TenantA, id, Tag(started.Value!.Version), Token);
        var registered = await harness.Commands.RegisterShipmentAsync(caller, Seed.TenantA, id, new ShipmentRequest("Example Post", null, "n"), Tag(packed.Value!.Version), Token);
        var tracked = await harness.Commands.UpdateTrackingAsync(caller, Seed.TenantA, id, "TRK-1", Tag(registered.Value!.Version), Token);
        var dispatched = await harness.Commands.DispatchAsync(caller, Seed.TenantA, id, Tag(tracked.Value!.Version), Token);
        var delivered = await harness.Commands.ConfirmDeliveryAsync(caller, Seed.TenantA, id, Tag(dispatched.Value!.Version), Token);

        Assert.All(new[] { started, packed, registered, tracked, dispatched, delivered }, result => Assert.Equal(CommandStatus.Ok, result.Status));
        Assert.Equal("Delivered", delivered.Value!.Status);
        Assert.Equal(7, delivered.Value.Version);
        Assert.Equal(7, await CountAsync("FulfillmentTransitions", id));
        Assert.Equal(["FulfillmentCreated", "ShipmentDispatched", "FulfillmentDelivered"],
            (await database.RowsAsync("SELECT EventType FROM OutboxMessages WHERE Envelope LIKE '%' + CAST(@id AS varchar(40)) + '%' ORDER BY Sequence", ("@id", id))).Select(row => (string)row["EventType"]!));
        var dispatchedPayload = await database.ScalarAsync<string>("SELECT Envelope FROM OutboxMessages WHERE EventType = 'ShipmentDispatched' AND Envelope LIKE '%' + CAST(@id AS varchar(40)) + '%'", ("@id", id));
        Assert.Contains("\"trackingReference\":\"TRK-1\"", dispatchedPayload, StringComparison.Ordinal);
        Assert.Equal(
            ("corr-request", "corr-request"),
            (await database.RowsAsync("SELECT Envelope FROM OutboxMessages WHERE EventType = 'FulfillmentDelivered' AND Envelope LIKE '%' + CAST(@id AS varchar(40)) + '%'", ("@id", id)))
                .Select(row => System.Text.Json.JsonDocument.Parse((string)row["Envelope"]!).RootElement)
                .Select(e => (e.GetProperty("correlationId").GetString()!, e.GetProperty("causationId").GetString()!)).Single());
    }

    // --- the intake and the closure ---------------------------------------------------------------------------

    private static OrderSnapshotData SnapshotFor(Guid orderId) =>
        new(orderId, Seed.TenantA, "EC-0000000042", Seed.Customer, "EUR", Seed.T0, [new SnapshotLine(1, Guid.NewGuid(), Guid.NewGuid(), "SKU", "Name", [], 1)]);

    private sealed class FixedSnapshotClient(Func<Guid, OrderSnapshotData> snapshot, Func<Task>? delay = null) : IOrderSnapshotClient
    {
        public async Task<SnapshotAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken)
        {
            if (delay is not null)
            {
                await delay();
            }

            return new SnapshotAnswer(SnapshotAnswerKind.Found, snapshot(orderId));
        }
    }

    private static Task<string> ConfirmAsync(PersistenceHarness harness, Guid orderId) =>
        harness.Gate.ExecuteAsync(
            "test.confirmed",
            async (session, token) => WriteDecision.Commit(
                await OrderFacts.ApplyConfirmedAsync(session, Seed.TenantA, orderId, "EC-0000000042", Guid.NewGuid(), "corr-confirm", token)),
            Token);

    private static Task<string> CloseAsync(PersistenceHarness harness, Guid orderId) =>
        harness.Gate.ExecuteAsync(
            "test.closure",
            async (session, token) => WriteDecision.Commit(
                await OrderFacts.ApplyClosureAsync(session, Seed.TenantA, orderId, "OrderCancelled", Guid.NewGuid(), "corr-close", token)),
            Token);

    [Fact]
    public async Task AClosureRacingTheIntakeCompletion_NeverLeavesALiveFulfillmentBehindAClosedIntake()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var outcomes = new HashSet<string>();

        for (var round = 0; round < 12; round++)
        {
            var orderId = Guid.NewGuid();
            await ConfirmAsync(harness, orderId);
            var processor = new IntakeProcessor(new FixedSnapshotClient(SnapshotFor), harness.Gate, NullLogger<IntakeProcessor>.Instance);
            var claimed = new ClaimedIntake(orderId, Seed.TenantA, Guid.NewGuid(), "corr-confirm", 0);

            await RaceAllAsync(
                () => processor.ProcessAsync(claimed, Token),
                () => CloseAsync(harness, orderId));

            var intake = await database.ScalarAsync<string>("SELECT State FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId));
            var fulfillments = await database.RowsAsync("SELECT Status FROM Fulfillments WHERE OrderId = @o", ("@o", orderId));
            if (fulfillments.Count == 0)
            {
                Assert.Equal("Closed", intake);
                outcomes.Add("closure-first");
            }
            else
            {
                Assert.Equal("Fulfilled", intake);
                Assert.Equal("Cancelled", Assert.Single(fulfillments)["Status"]);
                outcomes.Add("cancelled-after-creation");
            }
        }

        Assert.NotEmpty(outcomes);
    }

    [Fact]
    public async Task AClosureRacingTheConfirmation_WithNoIntake_AlwaysEndsClosed_AndCreatesNothing()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);

        for (var round = 0; round < 12; round++)
        {
            var orderId = Guid.NewGuid();

            await RaceAllAsync(
                () => ConfirmAsync(harness, orderId),
                () => CloseAsync(harness, orderId));

            Assert.Equal("Closed", await database.ScalarAsync<string>("SELECT State FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId)));
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId)));
            Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        }
    }

    [Fact]
    public async Task AClosureThatArrivesWhileTheSnapshotIsFetched_WinsAtTheFinalReLock()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var orderId = Guid.NewGuid();
        await ConfirmAsync(harness, orderId);
        var client = new FixedSnapshotClient(SnapshotFor, () => CloseAsync(harness, orderId));
        var processor = new IntakeProcessor(client, harness.Gate, NullLogger<IntakeProcessor>.Instance);

        var outcome = await processor.ProcessAsync(new ClaimedIntake(orderId, Seed.TenantA, Guid.NewGuid(), "c", 0), Token);

        Assert.Equal(IntakeOutcome.Discarded, outcome);
        Assert.Equal("Closed", await database.ScalarAsync<string>("SELECT State FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
    }

    [Fact]
    public async Task TwoWorkersCompletingOneIntake_CreateExactlyOneFulfillmentAndOneEvent()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var orderId = Guid.NewGuid();
        await ConfirmAsync(harness, orderId);
        var processor = new IntakeProcessor(new FixedSnapshotClient(SnapshotFor), harness.Gate, NullLogger<IntakeProcessor>.Instance);
        var claimed = new ClaimedIntake(orderId, Seed.TenantA, Guid.NewGuid(), "corr-confirm", 0);

        var outcomes = await RaceAsync(() => processor.ProcessAsync(claimed, Token), () => processor.ProcessAsync(claimed, Token));

        Assert.Equal(1, outcomes.Count(o => o == IntakeOutcome.Fulfilled));
        Assert.Equal(1, outcomes.Count(o => o == IntakeOutcome.Discarded));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal("Fulfilled", await database.ScalarAsync<string>("SELECT State FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId)));
    }

    [Fact]
    public async Task TheIntakeCreatedFulfillment_PublishesFulfillmentCreatedWithTheConfirmingEventAsCause()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var orderId = Guid.NewGuid();
        await ConfirmAsync(harness, orderId);
        var confirmedEventId = Guid.NewGuid();
        var processor = new IntakeProcessor(new FixedSnapshotClient(SnapshotFor), harness.Gate, NullLogger<IntakeProcessor>.Instance);

        await processor.ProcessAsync(new ClaimedIntake(orderId, Seed.TenantA, confirmedEventId, "corr-confirm", 0), Token);

        var fulfillmentId = await database.ScalarAsync<Guid>("SELECT Id FROM Fulfillments WHERE OrderId = @o", ("@o", orderId));
        var envelope = System.Text.Json.JsonDocument.Parse(await database.ScalarAsync<string>(
            "SELECT Envelope FROM OutboxMessages WHERE EventType = 'FulfillmentCreated' AND Envelope LIKE '%' + CAST(@id AS varchar(40)) + '%'", ("@id", fulfillmentId))).RootElement;
        Assert.Equal(confirmedEventId.ToString(), envelope.GetProperty("causationId").GetString());
        Assert.Equal("corr-confirm", envelope.GetProperty("correlationId").GetString());
    }
}

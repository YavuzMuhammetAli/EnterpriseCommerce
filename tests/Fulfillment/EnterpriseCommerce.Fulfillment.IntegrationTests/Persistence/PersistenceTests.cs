using System.Text.Json;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Persistence;

/// <summary>The mapping, the constraints, the triggers, the atomic save and the outbox staging, on a real SQL Server.</summary>
public sealed class PersistenceTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<(PersistenceHarness Harness, Guid Id, Guid OrderId)> SeedAsync(FulfillmentStatus status = FulfillmentStatus.Shipped)
    {
        database.RequireAvailable();
        var harness = new PersistenceHarness(database.ConnectionString);
        var orderId = Guid.NewGuid();
        var fulfillment = await harness.SeedAtAsync(status, orderId);
        return (harness, fulfillment.Id, orderId);
    }

    // --- the mapping, and a restart ----------------------------------------------------------------------------

    [Fact]
    public async Task ASavedFulfillment_ReadsBackWhole_FromANewProcess()
    {
        var (first, id, orderId) = await SeedAsync(FulfillmentStatus.Delivered);
        await first.DisposeAsync();

        await using var restarted = new PersistenceHarness(database.ConnectionString);
        var loaded = await restarted.QueryAsync((queries, _) => queries.FindByOrderAsync(orderId, Token));

        Assert.NotNull(loaded);
        Assert.Equal(id, loaded.Id);
        Assert.Equal(FulfillmentStatus.Delivered, loaded.Status);
        Assert.Equal(6, loaded.Version);
        Assert.Equal(Seed.Customer, loaded.CustomerSubject);
        Assert.Equal(Seed.TenantA, loaded.TenantId);
        Assert.Equal(["Blue shirt é中", "Socks"], loaded.Lines.Select(line => line.Name));
        Assert.Equal([("size", "M"), ("color", "Blue")], loaded.Lines[0].Options.Select(option => (option.Key, option.Value)));
        Assert.Empty(loaded.Lines[1].Options);
        Assert.Equal(ShipmentStatus.Delivered, loaded.Shipment!.Status);
        Assert.Equal("Example Post", loaded.Shipment.CarrierName);
        Assert.Equal("Fragile", loaded.Shipment.Note);
        Assert.Equal(
            [
                FulfillmentAction.Create, FulfillmentAction.StartPreparation, FulfillmentAction.MarkPacked,
                FulfillmentAction.RegisterShipment, FulfillmentAction.Dispatch, FulfillmentAction.ConfirmDelivery,
            ],
            loaded.Transitions.OrderBy(t => t.OccurredAt).Select(t => t.Action));
        Assert.Equal(Seed.Merchant, loaded.Transitions.Single(t => t.Action == FulfillmentAction.Dispatch).ActorSubject);
    }

    [Fact]
    public async Task AStoredFulfillment_HasNoPriceColumnAnywhere()
    {
        database.RequireAvailable();

        var columns = await database.RowsAsync("SELECT c.name FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id WHERE t.name IN ('Fulfillments','FulfillmentLines','Shipments','FulfillmentTransitions','OrderIntakes')");

        Assert.DoesNotContain(columns, row => ((string)row["name"]!).Contains("Price", StringComparison.OrdinalIgnoreCase)
            || ((string)row["name"]!).Contains("Amount", StringComparison.OrdinalIgnoreCase)
            || ((string)row["name"]!).Contains("Total", StringComparison.OrdinalIgnoreCase)
            || ((string)row["name"]!).Contains("Address", StringComparison.OrdinalIgnoreCase));
    }

    // --- uniqueness -------------------------------------------------------------------------------------------

    [Fact]
    public async Task OneFulfillmentPerOrder_ASecondIsAConflict_AndLeavesNothingBehind()
    {
        var (harness, _, orderId) = await SeedAsync(FulfillmentStatus.Pending);
        await using var _1 = harness;
        var outboxBefore = await database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages");
        var transitionsBefore = await database.ScalarAsync<int>("SELECT COUNT(*) FROM FulfillmentTransitions");

        await Assert.ThrowsAsync<FulfillmentWriteConflictException>(() => harness.SaveAsync(Seed.Fulfillment(orderId)));

        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal(outboxBefore, await database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages"));
        Assert.Equal(transitionsBefore, await database.ScalarAsync<int>("SELECT COUNT(*) FROM FulfillmentTransitions"));
    }

    [Fact]
    public async Task OneShipmentPerFulfillment_ASecondRowIsRefused()
    {
        var (harness, id, _) = await SeedAsync(FulfillmentStatus.Packed);
        await using var _1 = harness;

        var error = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(
            "INSERT INTO Shipments (FulfillmentId, ProviderKind, CarrierName, TrackingReference, Note, Status, RegisteredAt, DispatchedAt, DeliveredAt, UpdatedAt) "
            + "SELECT FulfillmentId, ProviderKind, CarrierName, TrackingReference, Note, Status, RegisteredAt, DispatchedAt, DeliveredAt, UpdatedAt FROM Shipments WHERE FulfillmentId = @id",
            ("@id", id)));

        Assert.Contains(error.Number, new[] { 2601, 2627 });
    }

    // --- immutability, append-only, constraints ----------------------------------------------------------------

    [Theory]
    [InlineData("UPDATE FulfillmentLines SET Quantity = 9 WHERE FulfillmentId = @id")]
    [InlineData("UPDATE FulfillmentLines SET Name = N'changed' WHERE FulfillmentId = @id")]
    [InlineData("DELETE FROM FulfillmentLines WHERE FulfillmentId = @id")]
    public async Task TheLines_AreImmutable(string sql)
    {
        var (harness, id, _) = await SeedAsync(FulfillmentStatus.Pending);
        await using var _1 = harness;

        var error = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(sql, ("@id", id)));

        Assert.Equal(50401, error.Number);
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM FulfillmentLines WHERE FulfillmentId = @id", ("@id", id)));
    }

    [Theory]
    [InlineData("UPDATE FulfillmentTransitions SET Detail = N'rewritten' WHERE FulfillmentId = @id")]
    [InlineData("UPDATE FulfillmentTransitions SET ToStatus = 'Delivered' WHERE FulfillmentId = @id")]
    [InlineData("DELETE FROM FulfillmentTransitions WHERE FulfillmentId = @id")]
    public async Task TheHistory_IsAppendOnly(string sql)
    {
        var (harness, id, _) = await SeedAsync(FulfillmentStatus.Preparing);
        await using var _1 = harness;

        var error = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(sql, ("@id", id)));

        Assert.Equal(50402, error.Number);
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM FulfillmentTransitions WHERE FulfillmentId = @id", ("@id", id)));
    }

    [Theory]
    [InlineData("UPDATE Fulfillments SET Status = 'Bogus' WHERE Id = @id")]
    [InlineData("UPDATE Fulfillments SET Version = 0 WHERE Id = @id")]
    [InlineData("UPDATE Fulfillments SET Currency = 'JPY' WHERE Id = @id")]
    [InlineData("UPDATE Fulfillments SET OrderNumber = 'EC-12' WHERE Id = @id")]
    [InlineData("UPDATE Fulfillments SET InterventionRequired = 1, InterventionReason = N'x' WHERE Id = @id")]
    [InlineData("UPDATE Shipments SET TrackingReference = 'has space' WHERE FulfillmentId = @id")]
    [InlineData("UPDATE Shipments SET TrackingReference = N'café' WHERE FulfillmentId = @id")]
    [InlineData("UPDATE Shipments SET Status = 'Delivered' WHERE FulfillmentId = @id")]
    [InlineData("UPDATE Shipments SET CarrierName = N'' WHERE FulfillmentId = @id")]
    [InlineData("UPDATE OrderIntakes SET State = 'Bogus'")]
    public async Task ACheckConstraint_BacksEveryDomainRule(string sql)
    {
        var (harness, id, orderId) = await SeedAsync(FulfillmentStatus.Packed);
        await using var _1 = harness;
        await database.ExecuteAsync(
            "INSERT INTO OrderIntakes (OrderId, TenantId, OrderNumber, State, Attempts, NextAttemptAt, CreatedAt, UpdatedAt) VALUES (@o, @t, 'EC-0000000042', 'AwaitingSnapshot', 0, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET())",
            ("@o", Guid.NewGuid()), ("@t", Seed.TenantA));

        var error = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(sql, ("@id", id)));

        Assert.Equal(547, error.Number);
        _ = orderId;
    }

    [Fact]
    public async Task ALineWithQuantityZero_IsRefusedByTheDatabase()
    {
        var (harness, id, _) = await SeedAsync(FulfillmentStatus.Pending);
        await using var _1 = harness;

        var error = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(
            "INSERT INTO FulfillmentLines (FulfillmentId, LineNumber, ProductId, VariantId, Sku, Name, Quantity, Options) VALUES (@id, 9, NEWID(), NEWID(), 's', 'n', 0, '[]')",
            ("@id", id)));

        Assert.Equal(547, error.Number);
    }

    // --- all or nothing ---------------------------------------------------------------------------------------

    [Fact]
    public async Task ARolledBackWrite_LeavesNothing()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var fulfillment = Seed.Fulfillment();
        var outboxBefore = await database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages");

        await harness.Gate.ExecuteAsync(
            "test.rollback",
            (session, _) =>
            {
                session.UseMessageMetadata(new MessageMetadata("c", "c"));
                session.Add(fulfillment);
                return Task.FromResult(WriteDecision.Rollback(0));
            },
            Token);

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE Id = @id", ("@id", fulfillment.Id)));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM FulfillmentTransitions WHERE FulfillmentId = @id", ("@id", fulfillment.Id)));
        Assert.Equal(outboxBefore, await database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages"));
    }

    [Fact]
    public async Task AWorkThatThrows_LeavesNothing()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var fulfillment = Seed.Fulfillment();

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Gate.ExecuteAsync<int>(
            "test.throw",
            (session, _) =>
            {
                session.UseMessageMetadata(new MessageMetadata("c", "c"));
                session.Add(fulfillment);
                throw new InvalidOperationException("boom");
            },
            Token));

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE Id = @id", ("@id", fulfillment.Id)));
    }

    [Fact]
    public async Task ASaveWithEventsAndNoMessageMetadata_FailsClosedAndWritesNothing()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var fulfillment = Seed.Fulfillment();

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Gate.ExecuteAsync(
            "test.nometadata",
            (session, _) =>
            {
                session.Add(fulfillment);
                return Task.FromResult(WriteDecision.Commit(0));
            },
            Token));

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE Id = @id", ("@id", fulfillment.Id)));
    }

    [Fact]
    public async Task ADispatchWithoutMetadata_ChangesNeitherTheStateNorTheHistoryNorTheOutbox()
    {
        var (harness, id, _) = await SeedAsync(FulfillmentStatus.Packed);
        await using var _1 = harness;
        var outbox = await database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages");

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Gate.ExecuteAsync(
            "test.dispatch-no-metadata",
            async (session, token) =>
            {
                var fulfillment = (await session.LockFulfillmentAsync(Seed.TenantA, id, token))!;
                fulfillment.Dispatch(Actor.Merchant(Seed.Merchant), "c", session.Now);
                return WriteDecision.Commit(0);
            },
            Token));

        Assert.Equal("Packed", await database.ScalarAsync<string>("SELECT Status FROM Fulfillments WHERE Id = @id", ("@id", id)));
        Assert.Equal(4, await database.ScalarAsync<int>("SELECT Version FROM Fulfillments WHERE Id = @id", ("@id", id)));
        Assert.Equal(4, await database.ScalarAsync<int>("SELECT COUNT(*) FROM FulfillmentTransitions WHERE FulfillmentId = @id", ("@id", id)));
        Assert.Equal(outbox, await database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages"));
    }

    [Fact]
    public async Task TwoStaleWritersOfOneFulfillment_OneWins_TheOtherIsAConflict()
    {
        var (harness, id, _) = await SeedAsync(FulfillmentStatus.Pending);
        await using var _1 = harness;
        await using var one = database.CreateContext();
        await using var two = database.CreateContext();
        var a = await one.Fulfillments.SingleAsync(f => f.Id == id, Token);
        var b = await two.Fulfillments.SingleAsync(f => f.Id == id, Token);
        a.StartPreparation(Actor.Merchant("a"), "c", Seed.T0);
        b.StartPreparation(Actor.Merchant("b"), "c", Seed.T0);
        await one.SaveChangesAsync(Token);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => two.SaveChangesAsync(Token));
    }

    // --- the outbox rows ---------------------------------------------------------------------------------------

    private async Task<List<JsonElement>> EnvelopesAsync(Guid fulfillmentId) =>
        [.. (await database.RowsAsync("SELECT Envelope FROM OutboxMessages ORDER BY Sequence"))
            .Select(row => JsonDocument.Parse((string)row["Envelope"]!).RootElement.Clone())
            .Where(envelope => envelope.GetProperty("aggregateId").GetGuid() == fulfillmentId)];

    [Fact]
    public async Task EveryEvent_IsStagedWithItsTopicKeyEnvelopeAndPayload()
    {
        var (harness, id, orderId) = await SeedAsync(FulfillmentStatus.Delivered);
        await using var _1 = harness;

        var envelopes = await EnvelopesAsync(id);

        Assert.Equal(["FulfillmentCreated", "ShipmentDispatched", "FulfillmentDelivered"], envelopes.Select(e => e.GetProperty("eventType").GetString()));
        Assert.All(envelopes, envelope =>
        {
            Assert.Equal("fulfillment", envelope.GetProperty("producer").GetString());
            Assert.Equal(1, envelope.GetProperty("eventVersion").GetInt32());
            Assert.Equal(Seed.TenantA, envelope.GetProperty("tenantId").GetGuid());
            Assert.Equal("corr-seed", envelope.GetProperty("correlationId").GetString());
            Assert.Equal("corr-seed", envelope.GetProperty("causationId").GetString());
            Assert.Equal(orderId, envelope.GetProperty("payload").GetProperty("orderId").GetGuid());
            Assert.Equal("EC-0000000042", envelope.GetProperty("payload").GetProperty("orderNumber").GetString());
        });

        var created = envelopes[0].GetProperty("payload");
        Assert.Equal("Pending", created.GetProperty("status").GetString());
        Assert.Equal(2, created.GetProperty("lineCount").GetInt32());
        Assert.Equal(1, created.GetProperty("fulfillmentVersion").GetInt32());

        var dispatched = envelopes[1].GetProperty("payload");
        Assert.Equal("Shipped", dispatched.GetProperty("status").GetString());
        Assert.Equal("Manual", dispatched.GetProperty("providerKind").GetString());
        Assert.Equal("Example Post", dispatched.GetProperty("carrierName").GetString());
        Assert.Equal("EX123456789", dispatched.GetProperty("trackingReference").GetString());
        Assert.Equal(Seed.T0.AddMinutes(4), dispatched.GetProperty("dispatchedAtUtc").GetDateTimeOffset());
        Assert.Equal(5, dispatched.GetProperty("fulfillmentVersion").GetInt32());

        var delivered = envelopes[2].GetProperty("payload");
        Assert.Equal("Delivered", delivered.GetProperty("status").GetString());
        Assert.Equal(6, delivered.GetProperty("fulfillmentVersion").GetInt32());

        var rows = await database.RowsAsync("SELECT Topic, MessageKey, EventType, EventVersion FROM OutboxMessages WHERE EventType = 'ShipmentDispatched' AND Envelope LIKE '%' + CAST(@id AS varchar(40)) + '%'", ("@id", id));
        var row = Assert.Single(rows);
        Assert.Equal("fulfillment.events", row["Topic"]);
        Assert.Equal(Seed.TenantA.ToString(), row["MessageKey"]);
    }

    [Fact]
    public async Task NoEnvelope_CarriesTheCustomerTheNoteTheActorOrAPrice()
    {
        var (harness, id, _) = await SeedAsync(FulfillmentStatus.Delivered);
        await using var _1 = harness;

        var text = string.Join('\n', (await EnvelopesAsync(id)).Select(e => e.GetRawText()));

        Assert.DoesNotContain(Seed.Customer, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Seed.Merchant, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Fragile", text, StringComparison.Ordinal);
        Assert.DoesNotContain("price", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("amount", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AClosure_StagesFulfillmentCancelled_WithTheCausingEventsMetadata()
    {
        var (harness, id, _) = await SeedAsync(FulfillmentStatus.Preparing);
        await using var _1 = harness;

        await harness.Gate.ExecuteAsync(
            "test.close",
            async (session, token) =>
            {
                session.UseMessageMetadata(new MessageMetadata("corr-close", "0193c0a0-2222-7000-8000-00000000000b"));
                var fulfillment = (await session.LockFulfillmentAsync(Seed.TenantA, id, token))!;
                fulfillment.ApplyClosure("OrderExpired", "corr-close", session.Now);
                return WriteDecision.Commit(0);
            },
            Token);

        var cancelled = (await EnvelopesAsync(id)).Single(e => e.GetProperty("eventType").GetString() == "FulfillmentCancelled");
        Assert.Equal("corr-close", cancelled.GetProperty("correlationId").GetString());
        Assert.Equal("0193c0a0-2222-7000-8000-00000000000b", cancelled.GetProperty("causationId").GetString());
        Assert.Equal("OrderExpired", cancelled.GetProperty("payload").GetProperty("reason").GetString());
        Assert.Equal("Cancelled", cancelled.GetProperty("payload").GetProperty("status").GetString());
        Assert.Equal(3, cancelled.GetProperty("payload").GetProperty("fulfillmentVersion").GetInt32());
    }
}

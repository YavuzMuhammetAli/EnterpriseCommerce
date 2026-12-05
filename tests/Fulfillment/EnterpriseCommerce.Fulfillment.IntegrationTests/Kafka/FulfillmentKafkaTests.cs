using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Fulfillment.UnitTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Kafka;

/// <summary>
/// Fulfillment's consumer, intake worker and relay on the real broker (ADR-038, ADR-039): <c>OrderConfirmed</c> becomes
/// an intake and then, through the worker and a stubbed Order, one fulfillment and one <c>FulfillmentCreated</c>; the
/// inbox deduplicates, selects versions and dead-letters; a closure before the confirmation leaves a tombstone.
/// </summary>
public sealed class FulfillmentKafkaTests(FulfillmentApiFixture fixture) : IClassFixture<FulfillmentApiFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly string Key = TestEvents.Merchant.ToString("D");

    [Fact]
    public async Task OrderConfirmed_BecomesOneIntake_ThenOneFulfillment_AndOneFulfillmentCreated_WithTheCausationChain()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics, workerEnabled: true);
        _ = factory.Services;
        var orderId = Guid.CreateVersion7();
        fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, TestEvents.Merchant));
        var confirmed = TestEvents.Confirmed(orderId, correlationId: "corr-kafka-flow");

        // Delivered twice: one intake, one fulfillment.
        await topics.Source.PublishAsync(Key, confirmed.ToJsonString(), TestEvents.Headers(confirmed));
        await topics.Source.PublishAsync(Key, confirmed.ToJsonString(), TestEvents.Headers(confirmed));

        var message = topics.Events.ReadUntil(messages => messages.Any(m => Aggregate(m, orderId)), Deadline).Single(m => Aggregate(m, orderId));
        Assert.Equal(Key, message.Message.Key);
        var envelope = Encoding.UTF8.GetString(message.Message.Value);
        EventSchemas.AssertValid(envelope);
        using var document = JsonDocument.Parse(envelope);
        Assert.Equal(("FulfillmentCreated", "corr-kafka-flow", confirmed["eventId"]!.GetValue<string>(), "fulfillment"), (
            document.RootElement.GetProperty("eventType").GetString(),
            document.RootElement.GetProperty("correlationId").GetString(),
            document.RootElement.GetProperty("causationId").GetString(),
            document.RootElement.GetProperty("producer").GetString()));
        Assert.Equal("FulfillmentCreated", Encoding.UTF8.GetString(message.Message.Headers.GetLastBytes("event-type")));

        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @e", ("@e", TestEvents.EventId(confirmed))));
        Assert.Equal(1, fixture.Order.CallsOf(orderId));
        await Eventually.TrueAsync(
            async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages WHERE PublishedAt IS NULL AND Envelope LIKE '%' + CONVERT(varchar(36), @o) + '%'", ("@o", orderId)) == 0,
            Deadline,
            "the outbox row is marked published");
    }

    [Fact]
    public async Task ADuplicateAndAnUnrelatedTenant_AreRecordedWithoutAnyExtraIntake_AndTheOtherTenantIsWarnedAbout()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics);
        _ = factory.Services;
        var orderId = Guid.CreateVersion7();
        var otherTenant = Guid.Parse("0193b6a0-22aa-7bbb-8ccc-0d0e0f101112");
        var confirmed = TestEvents.Confirmed(orderId);
        var sameOrderOtherTenant = TestEvents.Confirmed(orderId, otherTenant);
        var closureOtherTenant = TestEvents.Closed("OrderCancelled", orderId, otherTenant);
        var marker = TestEvents.Closed("OrderCancelled", Guid.CreateVersion7());

        foreach (var message in new[] { confirmed, confirmed, sameOrderOtherTenant, closureOtherTenant, marker })
        {
            await topics.Source.PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        }

        await Eventually.TrueAsync(async () => await Processed(marker) == 1, Deadline, "the consumer moved past the whole sequence");

        var intake = Assert.Single(await fixture.Database.RowsAsync("SELECT * FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal((TestEvents.Merchant, "AwaitingSnapshot"), ((Guid)intake["TenantId"]!, (string)intake["State"]!));
        Assert.Equal(1, await Processed(confirmed));
        Assert.Equal(1, await Processed(sameOrderOtherTenant));
        Assert.Equal(1, await Processed(closureOtherTenant));
        Assert.Contains(fixture.Logs.Events, logEvent => logEvent.Level == Serilog.Events.LogEventLevel.Warning && logEvent.MessageTemplate.Text.Contains("another tenant", StringComparison.Ordinal)
            && logEvent.Properties.TryGetValue("IntegrationEventId", out var id) && id.ToString().Contains(TestEvents.EventId(closureOtherTenant).ToString("D"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task AClosureBeforeTheConfirmation_LeavesATombstone_SoALateConfirmationNeverCreatesAnything()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics, workerEnabled: true);
        _ = factory.Services;
        var orderId = Guid.CreateVersion7();
        fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, TestEvents.Merchant));
        var expired = TestEvents.Closed("OrderExpired", orderId);
        var confirmed = TestEvents.Confirmed(orderId);
        var marker = TestEvents.Closed("OrderCancelled", Guid.CreateVersion7());

        foreach (var message in new[] { expired, confirmed, marker })
        {
            await topics.Source.PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        }

        await Eventually.TrueAsync(async () => await Processed(marker) == 1, Deadline, "the sequence was consumed");
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); // the worker had every chance to act

        Assert.Equal("Closed", (string)Assert.Single(await fixture.Database.RowsAsync("SELECT State FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId)))["State"]!);
        Assert.Equal(0, fixture.Order.CallsOf(orderId));
        Assert.Empty(await fixture.Database.RowsAsync("SELECT 1 FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal(1, await Processed(confirmed));
    }

    [Fact]
    public async Task AClosureOfAFulfilledOrder_CancelsItOnce_AndAStaleOrDuplicateClosureChangesNothing()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics, workerEnabled: true);
        _ = factory.Services;
        var orderId = Guid.CreateVersion7();
        fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, TestEvents.Merchant));
        var confirmed = TestEvents.Confirmed(orderId);
        await topics.Source.PublishAsync(Key, confirmed.ToJsonString(), TestEvents.Headers(confirmed));
        await Eventually.TrueAsync(async () => await Status(orderId) == "Pending", Deadline, "the fulfillment exists");

        // The cancellation twice (a duplicate), then an expiry of the same order (stale: it is already cancelled), then a marker.
        var cancelled = TestEvents.Closed("OrderCancelled", orderId, correlationId: "corr-closure");
        var staleExpiry = TestEvents.Closed("OrderExpired", orderId);
        var marker = TestEvents.Closed("OrderCancelled", Guid.CreateVersion7());
        foreach (var message in new[] { cancelled, cancelled, staleExpiry, marker })
        {
            await topics.Source.PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        }

        await Eventually.TrueAsync(async () => await Processed(marker) == 1, Deadline, "the sequence was consumed");

        Assert.Equal("Cancelled", await Status(orderId));
        var created = topics.Events.ReadUntil(messages => messages.Count(m => Aggregate(m, orderId)) >= 2, Deadline).Where(m => Aggregate(m, orderId)).ToList();
        var types = created.Select(m => JsonDocument.Parse(m.Message.Value).RootElement.GetProperty("eventType").GetString()).ToList();
        Assert.Equal(["FulfillmentCreated", "FulfillmentCancelled"], types);
        using var cancellation = JsonDocument.Parse(created[1].Message.Value);
        Assert.Equal(("corr-closure", cancelled["eventId"]!.GetValue<string>()), (
            cancellation.RootElement.GetProperty("correlationId").GetString(),
            cancellation.RootElement.GetProperty("causationId").GetString()));
        EventSchemas.AssertValid(Encoding.UTF8.GetString(created[1].Message.Value));
        Assert.Equal(1, await Processed(cancelled));
        Assert.Equal(1, await Processed(staleExpiry));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages WHERE EventType = 'FulfillmentCancelled' AND Envelope LIKE '%' + CONVERT(varchar(36), @o) + '%'", ("@o", orderId)));
    }

    [Fact]
    public async Task MalformedAndUnsupportedMessages_FollowTheConsumerRules()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics);
        _ = factory.Services;

        // A payload the schema refuses: dead-lettered at once, with its reason and the original bytes.
        var malformed = TestEvents.Closed("OrderCancelled", Guid.CreateVersion7(), reason: "not a token");
        await topics.Source.PublishAsync(Key, malformed.ToJsonString(), TestEvents.Headers(malformed));

        // A version Fulfillment does not support, and Order's other event types: acknowledged without a record.
        var unsupported = TestEvents.Envelope("OrderConfirmed", 2, [2], Guid.CreateVersion7(), TestEvents.Merchant, new JsonObject { ["anything"] = 1 });
        var awaiting = TestEvents.Envelope("OrderAwaitingPayment", 1, [1], Guid.CreateVersion7(), TestEvents.Merchant, new JsonObject { ["orderNumber"] = "EC-0000000042" });
        await topics.Source.PublishAsync(Key, unsupported.ToJsonString(), TestEvents.Headers(unsupported));
        await topics.Source.PublishAsync(Key, awaiting.ToJsonString(), TestEvents.Headers(awaiting));

        // A confirmation without its tenant is a producer defect too.
        var noTenant = TestEvents.Confirmed(Guid.CreateVersion7());
        noTenant["tenantId"] = null;
        await topics.Source.PublishAsync(Key, noTenant.ToJsonString(), TestEvents.Headers(noTenant));

        // A valid confirmation afterwards proves the partition moved past all of them.
        var orderId = Guid.CreateVersion7();
        var valid = TestEvents.Confirmed(orderId);
        await topics.Source.PublishAsync(Key, valid.ToJsonString(), TestEvents.Headers(valid));
        await Eventually.TrueAsync(async () => await Processed(valid) == 1, Deadline, "the valid confirmation behind them is applied");

        var letters = topics.DeadLetters.ReadUntil(messages => messages.Count >= 2, Deadline);
        var reasons = letters.Select(letter => Encoding.UTF8.GetString(letter.Message.Headers.GetLastBytes(KafkaInboxConsumer<FulfillmentDbContext>.ReasonHeader))).Order().ToList();
        Assert.Equal(["envelope-invalid:tenantId-required", "payload-invalid:reason"], reasons);
        Assert.Equal(malformed.ToJsonString(), Encoding.UTF8.GetString(letters.Single(letter => Encoding.UTF8.GetString(letter.Message.Headers.GetLastBytes(KafkaInboxConsumer<FulfillmentDbContext>.ReasonHeader)) == "payload-invalid:reason").Message.Value));
        foreach (var unrecorded in new[] { unsupported, awaiting, malformed, noTenant })
        {
            Assert.Equal(0, await Processed(unrecorded));
        }
    }

    [Fact]
    public async Task ARestartedConsumer_ResumesFromItsCommittedOffsets_AndAppliesNothingTwice()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        var group = $"test.fulfillment.group.{Guid.NewGuid():N}";
        var first = new[] { TestEvents.Confirmed(Guid.CreateVersion7()), TestEvents.Confirmed(Guid.CreateVersion7()) };
        var duringTheStop = TestEvents.Confirmed(Guid.CreateVersion7());
        foreach (var message in first)
        {
            await topics.Source.PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        }

        await using (var before = Host(topics, group: group))
        {
            _ = before.Services;
            await Eventually.TrueAsync(async () => await Processed(first[1]) == 1, Deadline, "the first run consumed its messages");
            await Eventually.TrueAsync(async () => await KafkaTestEnvironment.CommittedAsync(group, topics.Source) == 2, Deadline, "the offsets are committed");
        }

        // A message arrives while no consumer runs.
        await topics.Source.PublishAsync(Key, duringTheStop.ToJsonString(), TestEvents.Headers(duringTheStop));

        await using (var after = Host(topics, group: group))
        {
            _ = after.Services;
            await Eventually.TrueAsync(async () => await Processed(duringTheStop) == 1, Deadline, "the restarted consumer applied the message it missed");
            await Eventually.TrueAsync(async () => await KafkaTestEnvironment.CommittedAsync(group, topics.Source) == 3, Deadline, "the offsets moved on");
        }

        foreach (var message in first.Append(duringTheStop))
        {
            Assert.Equal(1, await Processed(message));
        }
    }

    private async Task<int> Processed(JsonObject envelope) =>
        await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @e", ("@e", TestEvents.EventId(envelope)));

    private async Task<string> Status(Guid orderId) =>
        (await fixture.Database.RowsAsync("SELECT Status FROM Fulfillments WHERE OrderId = @o", ("@o", orderId))).Select(row => (string)row["Status"]!).SingleOrDefault() ?? string.Empty;

    private static bool Aggregate(Confluent.Kafka.ConsumeResult<string, byte[]> message, Guid orderId)
    {
        using var document = JsonDocument.Parse(message.Message.Value);
        return document.RootElement.GetProperty("payload").TryGetProperty("orderId", out var id) && id.GetGuid() == orderId;
    }

    /// <summary>A host with the broker configured: the relay publishes to the events topic and the consumer reads the source topic.</summary>
    private WebApplicationFactory<Program> Host(Topics topics, bool workerEnabled = false, string? group = null) =>
        FulfillmentKafkaHosts.Create(fixture, topics, workerEnabled, group);
}

/// <summary>The three topics of one Kafka test, created for it and deleted with it.</summary>
internal sealed class Topics : IAsyncDisposable
{
    private Topics(KafkaTestTopic events, KafkaTestTopic source, KafkaTestTopic deadLetters) => (Events, Source, DeadLetters) = (events, source, deadLetters);

    public KafkaTestTopic Events { get; }

    public KafkaTestTopic Source { get; }

    public KafkaTestTopic DeadLetters { get; }

    public static async Task<Topics> CreateAsync() => new(
        await KafkaTestEnvironment.CreateTopicAsync("fulfillment-events"),
        await KafkaTestEnvironment.CreateTopicAsync("order-events"),
        await KafkaTestEnvironment.CreateTopicAsync("fulfillment-orders-dlt"));

    public async ValueTask DisposeAsync()
    {
        await Events.DisposeAsync();
        await Source.DisposeAsync();
        await DeadLetters.DisposeAsync();
    }
}

internal static class FulfillmentKafkaHosts
{
    public static WebApplicationFactory<Program> Create(FulfillmentApiFixture fixture, Topics topics, bool workerEnabled, string? group) =>
        fixture.CreateFactory(configure: builder =>
        {
            builder.UseSetting("Fulfillment:Kafka:BootstrapServers", KafkaTestEnvironment.BootstrapServers);
            builder.UseSetting("Fulfillment:Kafka:MessageTimeout", "00:00:10");
            builder.UseSetting("Fulfillment:Outbox:PollInterval", "00:00:00.100");
            builder.UseSetting("Fulfillment:Outbox:MaxBackoff", "00:00:02");
            builder.UseSetting("Fulfillment:Outbox:Topic", topics.Events.Name);
            builder.UseSetting("Fulfillment:Consumer:Topic", topics.Source.Name);
            builder.UseSetting("Fulfillment:Consumer:GroupId", group ?? $"test.fulfillment.group.{Guid.NewGuid():N}");
            builder.UseSetting("Fulfillment:Consumer:DeadLetterTopic", topics.DeadLetters.Name);
            builder.UseSetting("Fulfillment:Consumer:RetryInitialBackoff", "00:00:00.050");
            builder.UseSetting("Fulfillment:Consumer:RetryMaxBackoff", "00:00:00.200");
            builder.UseSetting("Fulfillment:Intake:Enabled", workerEnabled ? "true" : "false");
            builder.UseSetting("Fulfillment:Intake:PollInterval", "00:00:00.100");
        });
}

/// <summary>
/// A real broker outage (ADR-023 section 6): the broker's container is stopped and started again. It runs alone, after
/// the parallel tests, because it stops the shared broker.
/// </summary>
[Collection(nameof(FulfillmentKafkaOutageCollection))]
public sealed class FulfillmentKafkaOutageTests(FulfillmentApiFixture fixture) : IClassFixture<FulfillmentApiFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(120);

    [Fact]
    public async Task WhileKafkaIsDown_FulfillmentsAreStillCreated_AttemptsGrow_HealthDegrades_AndTheBacklogDrainsAfterwards()
    {
        fixture.RequireAvailable();
        var container = KafkaTestEnvironment.RequireRestartableBroker();
        await using var topics = await Topics.CreateAsync();
        await using var factory = FulfillmentKafkaHosts.Create(fixture, topics, workerEnabled: false, group: null);
        using var client = factory.CreateClient();
        var orders = Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).ToList();

        await KafkaTestEnvironment.DockerAsync("stop", container);
        try
        {
            // Business processing never needs Kafka: the intakes are applied in the database and the worker creates the fulfillments.
            foreach (var orderId in orders)
            {
                fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, TestEvents.Merchant));
                await TestEvents.ApplyAsync(factory, TestEvents.Confirmed(orderId));
            }

            await fixture.RunIntakesAsync(factory);
            foreach (var orderId in orders)
            {
                Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
            }

            await Eventually.TrueAsync(
                async () => await fixture.Database.ScalarAsync<int>("SELECT COALESCE(MAX(Attempts), 0) FROM OutboxMessages WHERE PublishedAt IS NULL") >= 2,
                Deadline,
                "failed attempts recorded on the head row");
            await Eventually.TrueAsync(async () => await Health(client, "/health/outbox") == "Degraded", Deadline, "the outbox check reports Degraded");
            Assert.Equal("Healthy", await Health(client, "/health/ready"));
        }
        finally
        {
            await KafkaTestEnvironment.DockerAsync("start", container);
        }

        await Eventually.TrueAsync(
            async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages WHERE PublishedAt IS NULL") == 0,
            Deadline,
            "the backlog drained");
        Assert.Equal("Healthy", await Health(client, "/health/outbox"));
        var published = topics.Events.ReadUntil(messages => orders.All(orderId => messages.Any(message => Published(message, orderId))), Deadline);
        Assert.All(orders, orderId => Assert.Single(published, message => Published(message, orderId)));
        Assert.All(published, message => Assert.Equal(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(TestEvents.Merchant.ToString("D"))), message.Message.Key));
    }

    private static bool Published(Confluent.Kafka.ConsumeResult<string, byte[]> message, Guid orderId)
    {
        using var document = JsonDocument.Parse(message.Message.Value);
        return document.RootElement.GetProperty("payload").GetProperty("orderId").GetGuid() == orderId;
    }

    private static async Task<string> Health(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }
}

/// <summary>Stops the shared broker: runs alone, after the parallel tests.</summary>
[CollectionDefinition(nameof(FulfillmentKafkaOutageCollection), DisableParallelization = true)]
public sealed class FulfillmentKafkaOutageCollection;

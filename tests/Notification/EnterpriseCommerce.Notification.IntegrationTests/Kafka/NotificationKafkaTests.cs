using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Messaging;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.IntegrationTests.Kafka;

/// <summary>
/// Notification's three consumers on the real broker (ADR-044): every matrix event stages exactly its rows, duplicates stage
/// once, unsupported and malformed messages follow the consumer rules, a restart loses and repeats nothing, and the inbox
/// record commits with the rows or not at all.
/// </summary>
public sealed class NotificationKafkaTests(NotificationApiFixture fixture) : IClassFixture<NotificationApiFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly string Key = TestEvents.Merchant.ToString("D");

    public static TheoryData<string> MatrixCases() =>
    [
        "OrderConfirmed",
        "OrderExpired",
        "PaymentFailed",
        "ShipmentDispatched",
        "FulfillmentDelivered",
        "FulfillmentCancelled",
    ];

    [Theory]
    [MemberData(nameof(MatrixCases))]
    public async Task EachMatrixEvent_StagesExactlyItsRows_WithTheCorrelationAndTheCausation_AndADuplicateStagesNothingMore(string eventType)
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics);
        _ = factory.Services;
        var orderId = Guid.CreateVersion7();
        var message = Build(eventType, orderId);
        var marker = TestEvents.OrderExpired(Guid.CreateVersion7());

        // Delivered twice, then a marker on the same topic to know the partition moved past both.
        var source = topics.SourceOf(message);
        await source.PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        await source.PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        var markerSource = topics.SourceOf(marker);
        await markerSource.PublishAsync(Key, marker.ToJsonString(), TestEvents.Headers(marker));
        await Eventually.TrueAsync(async () => await Processed(marker) == 1, Deadline, "the consumer moved past the marker");
        await Eventually.TrueAsync(async () => await Processed(message) == 1, Deadline, "the fact was recorded");

        var rows = await fixture.Database.RowsAsync("SELECT Kind, Status, CorrelationId, CausationId, SourceEventId, TenantId, RecipientSubject FROM Notifications WHERE OrderId = @o ORDER BY Kind", ("@o", orderId));
        Assert.Equal(ExpectedKinds(eventType).Order().ToList(), rows.Select(row => (string)row["Kind"]!).ToList());
        Assert.All(rows, row =>
        {
            Assert.Equal("Pending", (string)row["Status"]!);
            Assert.Equal("corr-notification-consumer", (string)row["CorrelationId"]!);
            Assert.Equal(TestEvents.EventId(message).ToString("D"), (string)row["CausationId"]!);
            Assert.Equal(TestEvents.EventId(message), (Guid)row["SourceEventId"]!);
            Assert.Equal(TestEvents.Merchant, (Guid)row["TenantId"]!);
            Assert.Null(row["RecipientSubject"]);
        });
        Assert.Equal(1, await Processed(message));
    }

    [Theory]
    [InlineData("PaymentWindowElapsed")]
    [InlineData("OrderClosed")]
    public async Task APaymentFailedCoveredByOrderExpired_StagesNothing(string reason)
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics);
        _ = factory.Services;
        var orderId = Guid.CreateVersion7();
        var covered = TestEvents.PaymentFailed(orderId, reason);
        var unknown = TestEvents.PaymentFailed(orderId, "ProviderFraudCheck");
        var marker = TestEvents.PaymentFailed(Guid.CreateVersion7());

        foreach (var message in new[] { covered, unknown, marker })
        {
            await topics.Payments.PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        }

        await Eventually.TrueAsync(async () => await Processed(marker) == 1, Deadline, "the consumer moved past the whole sequence");

        Assert.Empty(await fixture.Database.RowsAsync("SELECT 1 FROM Notifications WHERE OrderId = @o", ("@o", orderId)));
    }

    [Fact]
    public async Task AStaleFact_IsStagedSuppressed_NeverSent()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics);
        _ = factory.Services;
        var orderId = Guid.CreateVersion7();
        var stale = TestEvents.OrderConfirmed(orderId, occurredAt: DateTimeOffset.UtcNow.AddHours(-100));

        await topics.Orders.PublishAsync(Key, stale.ToJsonString(), TestEvents.Headers(stale));
        await Eventually.TrueAsync(async () => await Processed(stale) == 1, Deadline, "the stale fact was applied");

        var rows = await fixture.Database.RowsAsync("SELECT Kind, Status, LastErrorCode FROM Notifications WHERE OrderId = @o", ("@o", orderId));
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(("Suppressed", StaleFactRule.SuppressionCode), ((string)row["Status"]!, (string)row["LastErrorCode"]!)));
    }

    [Fact]
    public async Task MalformedAndUnsupportedMessages_FollowTheConsumerRules()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics);
        _ = factory.Services;

        // A payload the schema refuses: dead-lettered with its reason, the original bytes and the tenant key.
        var malformed = TestEvents.OrderConfirmed(Guid.CreateVersion7());
        malformed["payload"]!["orderNumber"] = "42";
        await topics.Orders.PublishAsync(Key, malformed.ToJsonString(), TestEvents.Headers(malformed));

        // A confirmation without its tenant is a producer defect too.
        var noTenant = TestEvents.OrderExpired(Guid.CreateVersion7());
        noTenant["tenantId"] = null;
        await topics.Orders.PublishAsync(Key, noTenant.ToJsonString(), TestEvents.Headers(noTenant));

        // A version Notification does not support, and event types it does not handle: acknowledged without a record.
        var unsupported = TestEvents.Envelope("order", "OrderConfirmed", 2, [2], Guid.CreateVersion7(), TestEvents.Merchant, new JsonObject { ["anything"] = 1 });
        var otherType = TestEvents.Envelope("order", "OrderAwaitingPayment", 1, [1], Guid.CreateVersion7(), TestEvents.Merchant, new JsonObject { ["orderNumber"] = TestEvents.OrderNumber });
        foreach (var message in new[] { unsupported, otherType })
        {
            await topics.Orders.PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        }

        // A valid message afterwards proves the partition moved past all of them.
        var valid = TestEvents.OrderExpired(Guid.CreateVersion7());
        await topics.Orders.PublishAsync(Key, valid.ToJsonString(), TestEvents.Headers(valid));
        await Eventually.TrueAsync(async () => await Processed(valid) == 1, Deadline, "the valid message behind them is applied");

        var letters = topics.OrdersDeadLetters.ReadUntil(messages => messages.Count >= 2, Deadline);
        string Reason(Confluent.Kafka.ConsumeResult<string, byte[]> letter) => Encoding.UTF8.GetString(letter.Message.Headers.GetLastBytes(KafkaInboxConsumer<NotificationDbContext>.ReasonHeader));
        Assert.Equal(["envelope-invalid:tenantId-required", "payload-invalid:orderNumber"], letters.Select(Reason).Order().ToList());
        var letter = letters.Single(candidate => Reason(candidate) == "payload-invalid:orderNumber");
        Assert.Equal(malformed.ToJsonString(), Encoding.UTF8.GetString(letter.Message.Value));
        Assert.All(letters, dead => Assert.Equal(Key, dead.Message.Key));
        foreach (var unrecorded in new[] { unsupported, otherType, malformed, noTenant })
        {
            Assert.Equal(0, await Processed(unrecorded));
        }
    }

    [Fact]
    public async Task ARestartedConsumer_ResumesFromItsCommittedOffsets_AndStagesNothingTwice()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        var group = $"test.notification.orders.{Guid.NewGuid():N}";
        var first = new[] { TestEvents.OrderExpired(Guid.CreateVersion7()), TestEvents.OrderExpired(Guid.CreateVersion7()) };
        var duringTheStop = TestEvents.OrderExpired(Guid.CreateVersion7());
        foreach (var message in first)
        {
            await topics.Orders.PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        }

        await using (var before = Host(topics, orderGroup: group))
        {
            _ = before.Services;
            await Eventually.TrueAsync(async () => await Processed(first[1]) == 1, Deadline, "the first run consumed its messages");
            await Eventually.TrueAsync(async () => await KafkaTestEnvironment.CommittedAsync(group, topics.Orders) == 2, Deadline, "the offsets are committed");
        }

        await topics.Orders.PublishAsync(Key, duringTheStop.ToJsonString(), TestEvents.Headers(duringTheStop));

        await using (var after = Host(topics, orderGroup: group))
        {
            _ = after.Services;
            await Eventually.TrueAsync(async () => await Processed(duringTheStop) == 1, Deadline, "the restarted consumer applied the message it missed");
            await Eventually.TrueAsync(async () => await KafkaTestEnvironment.CommittedAsync(group, topics.Orders) == 3, Deadline, "the offsets moved on");
        }

        foreach (var message in first.Append(duringTheStop))
        {
            Assert.Equal(1, await Processed(message));
            var orderId = Guid.Parse(message["aggregateId"]!.GetValue<string>());
            Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE OrderId = @o", ("@o", orderId)));
        }
    }

    [Fact]
    public async Task TheInboxRecordAndTheRows_CommitTogether_AFailureInStagingLeavesNeither()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics, consume: false);
        var orderId = Guid.CreateVersion7();
        var confirmed = TestEvents.OrderConfirmed(orderId);
        var read = TestEvents.Read(confirmed);
        var real = TestEvents.HandlerOf(factory, NotificationConsumers.Orders, "OrderConfirmed");
        var store = factory.Services.GetRequiredService<SqlInboxStore<NotificationDbContext>>();

        // The handler stages both rows in the inbox transaction, then fails: the whole transaction rolls back.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ApplyAsync(new ConsumedFact(read, NotificationConsumers.OrdersGroupId), new FailingAfterStaging(real), TestContext.Current.CancellationToken));

        Assert.Equal(0, await Processed(confirmed));
        Assert.Empty(await fixture.Database.RowsAsync("SELECT 1 FROM Notifications WHERE OrderId = @o", ("@o", orderId)));

        // The same fact, applied without the failure, then commits both and a redelivery changes nothing.
        var (applied, effect) = await store.ApplyAsync(new ConsumedFact(read, NotificationConsumers.OrdersGroupId), real, TestContext.Current.CancellationToken);
        Assert.Equal((InboxResult.Applied, "staged_many"), (applied, effect));
        var (again, _) = await store.ApplyAsync(new ConsumedFact(read, NotificationConsumers.OrdersGroupId), real, TestContext.Current.CancellationToken);
        Assert.Equal(InboxResult.Duplicate, again);
        Assert.Equal(2, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal(1, await Processed(confirmed));
    }

    [Fact]
    public async Task TheConsumerHealthCheck_ReportsHealthy_WhileTheConsumersRun_AndItIsNeverPartOfReadiness()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var topics = await Topics.CreateAsync();
        await using var factory = Host(topics);
        using var client = factory.CreateClient();

        await Eventually.TrueAsync(async () => await Health(client, "/health/consumer") == "Healthy", Deadline, "the consumers report Healthy");
        Assert.Equal("Healthy", await Health(client, "/health/ready"));
    }

    private static JsonObject Build(string eventType, Guid orderId) => eventType switch
    {
        "OrderConfirmed" => TestEvents.OrderConfirmed(orderId),
        "OrderExpired" => TestEvents.OrderExpired(orderId),
        "PaymentFailed" => TestEvents.PaymentFailed(orderId),
        "ShipmentDispatched" => TestEvents.ShipmentDispatched(orderId),
        "FulfillmentDelivered" => TestEvents.FulfillmentDelivered(orderId),
        "FulfillmentCancelled" => TestEvents.FulfillmentCancelled(orderId),
        _ => throw new ArgumentOutOfRangeException(nameof(eventType)),
    };

    private static string[] ExpectedKinds(string eventType) => eventType switch
    {
        "OrderConfirmed" => [NotificationKind.OrderConfirmed.Key, NotificationKind.MerchantOrderReceived.Key],
        "OrderExpired" => [NotificationKind.OrderExpired.Key],
        "PaymentFailed" => [NotificationKind.PaymentDeclined.Key],
        "ShipmentDispatched" => [NotificationKind.ShipmentDispatched.Key],
        "FulfillmentDelivered" => [NotificationKind.OrderDelivered.Key],
        "FulfillmentCancelled" => [NotificationKind.FulfillmentCancelled.Key],
        _ => throw new ArgumentOutOfRangeException(nameof(eventType)),
    };

    private async Task<int> Processed(JsonObject envelope) =>
        await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @e", ("@e", TestEvents.EventId(envelope)));

    private static async Task<string> Health(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A host with the broker configured: the three consumers read the test topics, and the delivery worker is off so staged rows stay as staged.</summary>
    private WebApplicationFactory<Program> Host(Topics topics, string? orderGroup = null, bool consume = true) =>
        fixture.CreateFactory(configure: builder =>
        {
            builder.UseSetting("Notification:Delivery:Enabled", "false");
            if (!consume)
            {
                return;
            }

            builder.UseSetting("Notification:Kafka:BootstrapServers", KafkaTestEnvironment.BootstrapServers);
            builder.UseSetting("Notification:Kafka:MessageTimeout", "00:00:10");
            Consumer(builder, "OrderConsumer", topics.Orders, topics.OrdersDeadLetters, orderGroup);
            Consumer(builder, "PaymentConsumer", topics.Payments, topics.PaymentsDeadLetters, null);
            Consumer(builder, "FulfillmentConsumer", topics.Fulfillments, topics.FulfillmentsDeadLetters, null);
        });

    private static void Consumer(IWebHostBuilder builder, string section, KafkaTestTopic source, KafkaTestTopic deadLetters, string? group)
    {
        builder.UseSetting($"Notification:{section}:Topic", source.Name);
        builder.UseSetting($"Notification:{section}:GroupId", group ?? $"test.notification.{section}.{Guid.NewGuid():N}");
        builder.UseSetting($"Notification:{section}:DeadLetterTopic", deadLetters.Name);
        builder.UseSetting($"Notification:{section}:RetryInitialBackoff", "00:00:00.050");
        builder.UseSetting($"Notification:{section}:RetryMaxBackoff", "00:00:00.200");
    }

    /// <summary>Runs the real handler, then fails: the inbox transaction must roll the staged rows and the record back together.</summary>
    private sealed class FailingAfterStaging(IIntegrationEventHandler<NotificationDbContext> inner) : IIntegrationEventHandler<NotificationDbContext>
    {
        public string Producer => inner.Producer;

        public string EventType => inner.EventType;

        public IReadOnlySet<int> ImplementedVersions => inner.ImplementedVersions;

        public int DefaultPreferredVersion => inner.DefaultPreferredVersion;

        public string? Validate(ReceivedEnvelope envelope, int version) => inner.Validate(envelope, version);

        public async Task<string> ApplyAsync(NotificationDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
        {
            await inner.ApplyAsync(context, fact, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            throw new InvalidOperationException("Forced failure after staging.");
        }
    }
}

/// <summary>The six topics of one Kafka test (three sources, three dead-letter topics), created for it and deleted with it.</summary>
internal sealed class Topics : IAsyncDisposable
{
    private Topics(KafkaTestTopic[] all) => (Orders, Payments, Fulfillments, OrdersDeadLetters, PaymentsDeadLetters, FulfillmentsDeadLetters) = (all[0], all[1], all[2], all[3], all[4], all[5]);

    public KafkaTestTopic Orders { get; }

    public KafkaTestTopic Payments { get; }

    public KafkaTestTopic Fulfillments { get; }

    public KafkaTestTopic OrdersDeadLetters { get; }

    public KafkaTestTopic PaymentsDeadLetters { get; }

    public KafkaTestTopic FulfillmentsDeadLetters { get; }

    public static async Task<Topics> CreateAsync() => new(
    [
        await KafkaTestEnvironment.CreateTopicAsync("order-events"),
        await KafkaTestEnvironment.CreateTopicAsync("payment-events"),
        await KafkaTestEnvironment.CreateTopicAsync("fulfillment-events"),
        await KafkaTestEnvironment.CreateTopicAsync("orders-dlt"),
        await KafkaTestEnvironment.CreateTopicAsync("payments-dlt"),
        await KafkaTestEnvironment.CreateTopicAsync("fulfillments-dlt"),
    ]);

    /// <summary>The source topic of the producer that writes the message.</summary>
    public KafkaTestTopic SourceOf(JsonObject envelope) => envelope["producer"]!.GetValue<string>() switch
    {
        "order" => Orders,
        "payment" => Payments,
        _ => Fulfillments,
    };

    public async ValueTask DisposeAsync()
    {
        foreach (var topic in new[] { Orders, Payments, Fulfillments, OrdersDeadLetters, PaymentsDeadLetters, FulfillmentsDeadLetters })
        {
            await topic.DisposeAsync();
        }
    }
}

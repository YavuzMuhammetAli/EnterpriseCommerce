using System.Text.Json.Nodes;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace EnterpriseCommerce.Notification.IntegrationTests.Kafka;

/// <summary>
/// A real broker outage (ADR-023 section 6, ADR-044): the broker's container is stopped and started again while the three
/// consumers run and events are waiting to be published. It runs alone, after the parallel tests, because it stops the
/// shared broker.
/// </summary>
[Collection(nameof(NotificationKafkaOutageCollection))]
public sealed class NotificationKafkaOutageTests(NotificationApiFixture fixture) : IClassFixture<NotificationApiFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(120);
    private static readonly string Key = TestEvents.Merchant.ToString("D");

    [Fact]
    public async Task WhileTheBrokerIsDown_TheConsumersKeepTheHostAlive_AndAfterItsRestartEveryEventIsAppliedOnce()
    {
        fixture.RequireAvailable();
        var container = KafkaTestEnvironment.RequireRestartableBroker();
        await using var topics = await Topics.CreateAsync();
        await using var factory = fixture.CreateFactory(configure: builder =>
        {
            builder.UseSetting("Notification:Delivery:Enabled", "false");
            builder.UseSetting("Notification:Kafka:BootstrapServers", KafkaTestEnvironment.BootstrapServers);
            builder.UseSetting("Notification:Kafka:MessageTimeout", "00:00:10");
            Consumer(builder, "OrderConsumer", topics.Orders, topics.OrdersDeadLetters);
            Consumer(builder, "PaymentConsumer", topics.Payments, topics.PaymentsDeadLetters);
            Consumer(builder, "FulfillmentConsumer", topics.Fulfillments, topics.FulfillmentsDeadLetters);
        });
        using var client = factory.CreateClient();

        // Before the outage: one batch, applied.
        var before = Batch();
        await PublishAsync(topics, before);
        await Eventually.TrueAsync(async () => await AppliedAsync(before) == before.Count, Deadline, "the first batch is applied");

        // The outage: the producer queues the second batch client-side (the broker is gone), and the consumers see no broker.
        var during = Batch();
        await KafkaTestEnvironment.DockerAsync("stop", container);
        Task publishing;
        try
        {
            publishing = PublishAsync(topics, during);
            await Task.Delay(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);

            Assert.Equal(0, await AppliedAsync(during));
            using var live = await client.GetAsync("/health/live", TestContext.Current.CancellationToken);
            Assert.True(live.IsSuccessStatusCode, "The host stays alive without a broker.");
            using var ready = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
            Assert.True(ready.IsSuccessStatusCode, "The broker is never part of readiness.");
        }
        finally
        {
            await KafkaTestEnvironment.DockerAsync("start", container);
        }

        // After the restart: the queued batch is delivered, the consumers recover on their own and apply it.
        await publishing.WaitAsync(Deadline, TestContext.Current.CancellationToken);
        await Eventually.TrueAsync(async () => await AppliedAsync(during) == during.Count, Deadline, "the batch published during the outage is applied after the restart");

        // No loss and no duplicate: every event is recorded once and every fact staged exactly its rows.
        foreach (var message in before.Concat(during))
        {
            Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @e", ("@e", TestEvents.EventId(message))));
        }

        foreach (var confirmed in before.Concat(during).Where(message => message["eventType"]!.GetValue<string>() == "OrderConfirmed"))
        {
            var orderId = Guid.Parse(confirmed["aggregateId"]!.GetValue<string>());
            Assert.Equal(2, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE OrderId = @o", ("@o", orderId)));
        }

        Assert.Equal(0, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) - COUNT(DISTINCT IdempotencyKey) FROM Notifications"));
        Assert.Equal(before.Count + during.Count, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents"));
        await Eventually.TrueAsync(async () => await Health(client, "/health/consumer") == "Healthy", Deadline, "the consumers report Healthy again");
    }

    /// <summary>Two order confirmations, one decline and one delivery: all three consumers have work.</summary>
    private static List<JsonObject> Batch() =>
    [
        TestEvents.OrderConfirmed(Guid.CreateVersion7()),
        TestEvents.OrderConfirmed(Guid.CreateVersion7()),
        TestEvents.PaymentFailed(Guid.CreateVersion7()),
        TestEvents.FulfillmentDelivered(Guid.CreateVersion7()),
    ];

    private static async Task PublishAsync(Topics topics, IEnumerable<JsonObject> messages)
    {
        foreach (var message in messages)
        {
            await topics.SourceOf(message).PublishAsync(Key, message.ToJsonString(), TestEvents.Headers(message));
        }
    }

    private async Task<int> AppliedAsync(IReadOnlyCollection<JsonObject> messages)
    {
        var applied = 0;
        foreach (var message in messages)
        {
            applied += await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @e", ("@e", TestEvents.EventId(message)));
        }

        return applied;
    }

    private static async Task<string> Health(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    }

    private static void Consumer(IWebHostBuilder builder, string section, KafkaTestTopic source, KafkaTestTopic deadLetters)
    {
        builder.UseSetting($"Notification:{section}:Topic", source.Name);
        builder.UseSetting($"Notification:{section}:GroupId", $"test.notification.{section}.{Guid.NewGuid():N}");
        builder.UseSetting($"Notification:{section}:DeadLetterTopic", deadLetters.Name);
        builder.UseSetting($"Notification:{section}:RetryInitialBackoff", "00:00:00.050");
        builder.UseSetting($"Notification:{section}:RetryMaxBackoff", "00:00:00.200");
    }
}

/// <summary>Stops the shared broker: runs alone, after the parallel tests.</summary>
[CollectionDefinition(nameof(NotificationKafkaOutageCollection), DisableParallelization = true)]
public sealed class NotificationKafkaOutageCollection;

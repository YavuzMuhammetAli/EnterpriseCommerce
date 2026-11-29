using System.Text;
using System.Text.Json;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Payment.UnitTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace EnterpriseCommerce.Payment.IntegrationTests.Kafka;

/// <summary>
/// Payment's events and its consumer on the real broker (ADR-036): the relay publishes committed events with their
/// correlation, and <c>payment.orders</c> applies Order's facts through the inbox with deduplication, version selection
/// and dead letters (ADR-033 sections 4 and 5).
/// </summary>
public sealed class PaymentKafkaTests(PaymentApiFixture fixture) : IClassFixture<PaymentApiFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task TheRelay_PublishesASucceededPayment_WithItsCorrelation_KeyedByTheMerchant()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var events = await KafkaTestEnvironment.CreateTopicAsync("payment-events");
        await using var source = await KafkaTestEnvironment.CreateTopicAsync("order-events");
        await using var deadLetters = await KafkaTestEnvironment.CreateTopicAsync("payment-orders-dlt");
        await using var factory = Host(events, source, deadLetters);
        _ = factory.Services;

        using var created = await fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer()), factory: factory, correlationId: "corr-kafka-1");
        var id = (await PaymentApiFixture.ReadAsync(created)).GetProperty("id").GetGuid();

        var message = events.ReadUntil(messages => messages.Any(m => AggregateOf(m.Message.Value) == id), Deadline).Single(m => AggregateOf(m.Message.Value) == id);
        Assert.Equal(TestEvents.Merchant.ToString("D"), message.Message.Key);
        var envelope = Encoding.UTF8.GetString(message.Message.Value);
        EventSchemas.AssertValid(envelope);
        using var document = JsonDocument.Parse(envelope);
        Assert.Equal(("PaymentSucceeded", "corr-kafka-1", "corr-kafka-1"), (
            document.RootElement.GetProperty("eventType").GetString(),
            document.RootElement.GetProperty("correlationId").GetString(),
            document.RootElement.GetProperty("causationId").GetString()));
        Assert.Equal("PaymentSucceeded", Encoding.UTF8.GetString(message.Message.Headers.GetLastBytes("event-type")));
        await Eventually.TrueAsync(async () => (await fixture.OutboxAsync(id)).All(row => row["PublishedAt"] is not null), Deadline, "the outbox row is marked published");
    }

    [Fact]
    public async Task TheConsumer_AppliesAClosureOnce_RefundsTheCharge_AndCausesItsHistory()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var events = await KafkaTestEnvironment.CreateTopicAsync("payment-events");
        await using var source = await KafkaTestEnvironment.CreateTopicAsync("order-events");
        await using var deadLetters = await KafkaTestEnvironment.CreateTopicAsync("payment-orders-dlt");
        await using var factory = Host(events, source, deadLetters);
        _ = factory.Services;
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        using var created = await fixture.CreateAsync(body, factory: factory);
        var id = (await PaymentApiFixture.ReadAsync(created)).GetProperty("id").GetGuid();
        var closure = TestEvents.Closed("OrderExpired", (Guid)body["orderId"]!);

        // The same fact delivered three times: one record, one effect.
        for (var i = 0; i < 3; i++)
        {
            await source.PublishAsync(TestEvents.Merchant.ToString("D"), closure.ToJsonString(), TestEvents.Headers(closure));
        }

        await Eventually.TrueAsync(async () => await fixture.StatusAsync(id) == "RefundPending", Deadline, "the closure is applied");
        await Eventually.TrueAsync(
            async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @id", ("@id", Guid.Parse(closure["eventId"]!.GetValue<string>()))) == 1,
            Deadline,
            "one processed-event record");
        await fixture.SettleAsync(id);

        Assert.Equal("Refunded", await fixture.StatusAsync(id));
        Assert.Single(await fixture.OperationsAsync(id), row => (string)row["Kind"]! == "Refund");
        var refundPending = (await fixture.TransitionsAsync(id)).Single(row => (string)row["ToStatus"]! == "RefundPending");
        Assert.Equal(("corr-payment-consumer", closure["eventId"]!.GetValue<string>()), ((string)refundPending["CorrelationId"]!, (string)refundPending["CausationId"]!));
    }

    [Fact]
    public async Task TheConsumer_KeepsAConfirmedPaymentSucceeded_ThroughADuplicateConfirmationAndStaleClosures()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var events = await KafkaTestEnvironment.CreateTopicAsync("payment-events");
        await using var source = await KafkaTestEnvironment.CreateTopicAsync("order-events");
        await using var deadLetters = await KafkaTestEnvironment.CreateTopicAsync("payment-orders-dlt");
        await using var factory = Host(events, source, deadLetters);
        _ = factory.Services;
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
        var orderId = (Guid)body["orderId"]!;
        using var created = await fixture.CreateAsync(body, factory: factory);
        var id = (await PaymentApiFixture.ReadAsync(created)).GetProperty("id").GetGuid();
        Assert.Equal("Succeeded", await fixture.StatusAsync(id));

        // One partition (the merchant's key), in this order: the confirmation twice, then stale closures of both kinds,
        // then an unrelated closure that marks the end of the sequence.
        var confirmation = TestEvents.Confirmed(orderId, id);
        var staleClosures = new[] { TestEvents.Closed("OrderCancelled", orderId), TestEvents.Closed("OrderExpired", orderId) };
        var marker = TestEvents.Closed("OrderCancelled", Guid.CreateVersion7());
        foreach (var message in new[] { confirmation, confirmation, staleClosures[0], staleClosures[1], marker })
        {
            await source.PublishAsync(TestEvents.Merchant.ToString("D"), message.ToJsonString(), TestEvents.Headers(message));
        }

        await Eventually.TrueAsync(
            async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OrderClosures WHERE EventId = @id", ("@id", Guid.Parse(marker["eventId"]!.GetValue<string>()))) == 1,
            Deadline,
            "the consumer moved past the whole sequence");
        await fixture.SettleAsync(id);

        var row = await fixture.PaymentRowAsync(id);
        Assert.Equal(("Succeeded", "Confirmed"), ((string)row["Status"]!, (string)row["OrderOutcome"]!));
        Assert.Equal(["Charge"], (await fixture.OperationsAsync(id)).Select(operation => (string)operation["Kind"]!));
        Assert.Equal(["Charge"], (await fixture.LedgerAsync(id)).Select(entry => (string)entry["Kind"]!));
        Assert.Equal(["Initiated", "Succeeded"], (await fixture.TransitionsAsync(id)).Select(transition => (string)transition["ToStatus"]!));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @id", ("@id", Guid.Parse(confirmation["eventId"]!.GetValue<string>()))));
        Assert.Empty(await fixture.Database.RowsAsync("SELECT * FROM OrderClosures WHERE OrderId = @order", ("@order", orderId)));
        foreach (var stale in staleClosures)
        {
            // Consumed and recorded, never dead-lettered or retried: a valid fact whose effect is none.
            Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @id", ("@id", Guid.Parse(stale["eventId"]!.GetValue<string>()))));
        }
    }

    [Fact]
    public async Task MalformedAndUnsupportedMessages_FollowTheConsumerRules()
    {
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await using var events = await KafkaTestEnvironment.CreateTopicAsync("payment-events");
        await using var source = await KafkaTestEnvironment.CreateTopicAsync("order-events");
        await using var deadLetters = await KafkaTestEnvironment.CreateTopicAsync("payment-orders-dlt");
        await using var factory = Host(events, source, deadLetters);
        _ = factory.Services;

        // A payload the schema refuses: dead-lettered at once, with its reason.
        var malformed = TestEvents.Closed("OrderCancelled", Guid.CreateVersion7(), reason: "not a token");
        await source.PublishAsync(TestEvents.Merchant.ToString("D"), malformed.ToJsonString(), TestEvents.Headers(malformed));

        // A version Payment does not support, and an event type it never handles: acknowledged without a record.
        var unsupported = TestEvents.Envelope("OrderCancelled", 2, [2], Guid.CreateVersion7(), TestEvents.Merchant, new System.Text.Json.Nodes.JsonObject { ["anything"] = 1 });
        var awaiting = TestEvents.Envelope("OrderAwaitingPayment", 1, [1], Guid.CreateVersion7(), TestEvents.Merchant, new System.Text.Json.Nodes.JsonObject { ["orderNumber"] = "EC-0000000042" });
        await source.PublishAsync(TestEvents.Merchant.ToString("D"), unsupported.ToJsonString(), TestEvents.Headers(unsupported));
        await source.PublishAsync(TestEvents.Merchant.ToString("D"), awaiting.ToJsonString(), TestEvents.Headers(awaiting));

        // A valid closure afterwards proves the partition moved past all of them.
        var valid = TestEvents.Closed("OrderCancelled", Guid.CreateVersion7());
        await source.PublishAsync(TestEvents.Merchant.ToString("D"), valid.ToJsonString(), TestEvents.Headers(valid));
        await Eventually.TrueAsync(
            async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OrderClosures WHERE EventId = @id", ("@id", Guid.Parse(valid["eventId"]!.GetValue<string>()))) == 1,
            Deadline,
            "the valid closure behind them is applied");

        var letter = Assert.Single(deadLetters.ReadUntil(messages => messages.Count >= 1, Deadline));
        Assert.Equal("payload-invalid:reason", Encoding.UTF8.GetString(letter.Message.Headers.GetLastBytes(KafkaInboxConsumer<Payment.Infrastructure.Persistence.PaymentDbContext>.ReasonHeader)));
        Assert.Equal(malformed.ToJsonString(), Encoding.UTF8.GetString(letter.Message.Value));
        foreach (var unrecorded in new[] { unsupported, awaiting, malformed })
        {
            Assert.Equal(0, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @id", ("@id", Guid.Parse(unrecorded["eventId"]!.GetValue<string>()))));
        }
    }

    /// <summary>A host with the broker configured: the relay publishes to <paramref name="events"/> and the consumer reads <paramref name="source"/>.</summary>
    private WebApplicationFactory<Program> Host(KafkaTestTopic events, KafkaTestTopic source, KafkaTestTopic deadLetters) =>
        fixture.CreateFactory(builder =>
        {
            builder.UseSetting("Payment:Kafka:BootstrapServers", KafkaTestEnvironment.BootstrapServers);
            builder.UseSetting("Payment:Kafka:MessageTimeout", "00:00:10");
            builder.UseSetting("Payment:Outbox:PollInterval", "00:00:00.100");
            builder.UseSetting("Payment:Outbox:MaxBackoff", "00:00:02");
            builder.UseSetting("Payment:Outbox:Topic", events.Name);
            builder.UseSetting("Payment:Consumer:Topic", source.Name);
            builder.UseSetting("Payment:Consumer:GroupId", $"test.payment.group.{Guid.NewGuid():N}");
            builder.UseSetting("Payment:Consumer:DeadLetterTopic", deadLetters.Name);
            builder.UseSetting("Payment:Consumer:RetryInitialBackoff", "00:00:00.050");
            builder.UseSetting("Payment:Consumer:RetryMaxBackoff", "00:00:00.200");
        });

    private static Guid AggregateOf(byte[] value) => JsonDocument.Parse(value).RootElement.GetProperty("aggregateId").GetGuid();
}

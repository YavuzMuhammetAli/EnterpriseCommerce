using System.Net;
using System.Text;
using System.Text.Json;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Order.UnitTests.Infrastructure;

namespace EnterpriseCommerce.Order.IntegrationTests.Kafka;

/// <summary>
/// Order's own events through the shared outbox relay to a real broker (ADR-033 sections 1 to 3): every transition that
/// Payment needs is published once, keyed by the merchant tenant, in the order's commit order, with the committed
/// envelope, payload schema and headers; failed checkouts publish nothing.
/// </summary>
public sealed class OrderPublicationTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    [Fact]
    public async Task AwaitingPaymentThenCancelled_ArePublished_InOrder_KeyedByTheMerchant_AndValidAgainstTheSchemas()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "publication");
        await using var host = harness.Start();
        var shop = Shop.Open(fixture, prices: [19.99m, 5.01m]);
        var orderId = await CheckoutAsync(host, shop, HttpStatusCode.Created, "corr-publication-checkout");
        using (var cancelled = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel", factory: host.Factory, headers: new Dictionary<string, string> { ["X-Correlation-ID"] = "corr-publication-cancel" }))
        {
            Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        }

        var messages = harness.Events.ReadUntil(read => read.Count(message => Mine(message.Message.Value, orderId)) >= 2, ConsumerHarness.Deadline)
            .Where(message => Mine(message.Message.Value, orderId))
            .ToList();

        Assert.Equal(2, messages.Count);
        Assert.All(messages, message => Assert.Equal(shop.Merchant.ToString("D"), message.Message.Key));
        Assert.Single(messages.Select(message => message.Partition.Value).Distinct());
        var envelopes = messages.Select(message => JsonDocument.Parse(message.Message.Value).RootElement.Clone()).ToList();
        Assert.Equal(["OrderAwaitingPayment", "OrderCancelled"], envelopes.Select(envelope => envelope.GetProperty("eventType").GetString()));
        Assert.Equal(["corr-publication-checkout", "corr-publication-cancel"], envelopes.Select(envelope => envelope.GetProperty("correlationId").GetString()));
        foreach (var (message, envelope) in messages.Zip(envelopes))
        {
            EventSchemas.AssertValid(Encoding.UTF8.GetString(message.Message.Value));
            Assert.Equal(
                [("event-id", envelope.GetProperty("eventId").GetString()), ("event-type", envelope.GetProperty("eventType").GetString()), ("event-version", "1"), ("correlation-id", envelope.GetProperty("correlationId").GetString()), ("content-type", "application/json")],
                message.Message.Headers.Select(header => (header.Key, (string?)Encoding.UTF8.GetString(header.GetValueBytes()))));
            Assert.Equal(shop.Merchant, envelope.GetProperty("tenantId").GetGuid());
        }

        var versions = envelopes.Select(envelope => envelope.GetProperty("payload").GetProperty("orderVersion").GetInt64()).ToList();
        Assert.Equal(versions.Order(), versions);
        var awaiting = envelopes[0].GetProperty("payload");
        Assert.Equal((50m, "EUR", 2), (awaiting.GetProperty("total").GetProperty("amount").GetDecimal(), awaiting.GetProperty("total").GetProperty("currency").GetString(), awaiting.GetProperty("lineCount").GetInt32()));
        Assert.Equal("CustomerRequested", envelopes[1].GetProperty("payload").GetProperty("reason").GetString());

        // ADR-023 section 4: no customer subject and no idempotency key in any message.
        Assert.All(messages, message => Assert.DoesNotContain(shop.Customer, Encoding.UTF8.GetString(message.Message.Value), StringComparison.Ordinal));
        await Eventually.TrueAsync(async () => await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE PublishedAt IS NULL AND Envelope LIKE '%{orderId}%'") == 0, ConsumerHarness.Deadline, "the order's rows are marked published");
    }

    [Fact]
    public async Task APaymentWindowThatElapses_PublishesOrderExpired_AndARefusedCheckoutPublishesNothing()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "expiry");
        await using var host = harness.Start();
        var shop = Shop.Open(fixture);
        var orderId = await CheckoutAsync(host, shop, HttpStatusCode.Created, "corr-window");

        // The deadline passes: the saga's release finds the reservation expired, and the order expires.
        await fixture.MakeDueAsync(orderId);
        Assert.True(await fixture.RunSagaAsync(orderId, host.Factory));
        Assert.Equal("Expired", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());

        var refused = Shop.Open(fixture, stock: 1);
        var failedId = await CheckoutAsync(host, refused, HttpStatusCode.Created, "corr-refused");
        Assert.Equal("CheckoutFailed", (await fixture.GetOrderAsync(refused.Customer, failedId)).GetProperty("status").GetString());

        var events = harness.OrderEvents(orderId, atLeast: 2);
        Assert.Equal(["OrderAwaitingPayment", "OrderExpired"], events.Select(envelope => envelope.GetProperty("eventType").GetString()));
        EventSchemas.AssertValid(events[1].GetRawText());
        Assert.Equal("PaymentWindowElapsed", events[1].GetProperty("payload").GetProperty("reason").GetString());
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE Envelope LIKE '%{failedId}%'"));
    }

    private async Task<Guid> CheckoutAsync(ConsumerHost host, Shop shop, HttpStatusCode expected, string correlationId)
    {
        using var response = await fixture.CheckoutAsync(shop.Customer, shop.CartVersion, factory: host.Factory, headers: new Dictionary<string, string> { ["X-Correlation-ID"] = correlationId });
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
    }

    private static bool Mine(byte[] value, Guid orderId) =>
        JsonDocument.Parse(value).RootElement.GetProperty("aggregateId").GetString() == orderId.ToString("D");
}

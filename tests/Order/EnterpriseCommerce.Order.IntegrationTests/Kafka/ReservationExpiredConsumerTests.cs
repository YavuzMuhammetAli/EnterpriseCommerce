using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Order.UnitTests.Infrastructure;

namespace EnterpriseCommerce.Order.IntegrationTests.Kafka;

/// <summary>
/// Order's consumption of Inventory's <c>ReservationExpired</c> through the inbox on a real broker and SQL Server
/// (ADR-033 sections 4 to 6): the business effects per saga state, the no-op cases that are still recorded, duplicates,
/// unhandled types and versions, dead letters, transient failures that are never dead-lettered, and restarts.
/// </summary>
public sealed class ReservationExpiredConsumerTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    [Fact]
    public async Task AnAwaitingOrder_Expires_AndPublishesOrderExpired_CausedByTheConsumedEvent()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "expiry");
        await using var host = harness.Start();
        var (shop, orderId, reservationId) = await AwaitingOrderAsync(host);
        var expired = Expired(shop, orderId, reservationId, correlationId: "corr-expired-awaiting");

        await harness.PublishAsync(expired);
        await host.WaitFinishedAsync(1);

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal(("Expired", "ReservationExpired"), (order.GetProperty("status").GetString(), order.GetProperty("closedReason").GetString()));
        Assert.Equal(["applied"], host.EffectsOf(EventId(expired)));
        Assert.Equal([(EventId(expired), "ReservationExpired", 1)], await harness.RecordsAsync());

        // The saga is settled: no release is due, because Inventory already ended the reservation.
        Assert.False(await fixture.RunSagaAsync(orderId));
        Assert.Equal(0, fixture.Stubs.Inventory.Releases);

        var events = harness.OrderEvents(orderId, atLeast: 2);
        var published = Assert.Single(events, envelope => envelope.GetProperty("eventType").GetString() == "OrderExpired");
        EventSchemas.AssertValid(published.GetRawText());
        Assert.Equal(("corr-expired-awaiting", EventId(expired).ToString("D")), (published.GetProperty("correlationId").GetString(), published.GetProperty("causationId").GetString()));
        Assert.Equal("ReservationExpired", published.GetProperty("payload").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task APendingOrderWhoseReservationExpiredBeforeItWasRecorded_FailsCheckout_WithTheReservationRecorded()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "pending");
        await using var host = harness.Start();

        // Inventory created the reservation, the answer was lost, and it expired before Order learned of it.
        var shop = Shop.Open(fixture);
        fixture.Stubs.Inventory.FailNextCreate(StubFailure.LostAnswer);
        var orderId = await CheckoutAsync(host, shop, HttpStatusCode.Accepted);
        var reservationId = fixture.Stubs.Inventory.Find(shop.Merchant, shop.ReservationKey(orderId))!.Value.Id;
        Assert.True(fixture.Stubs.Inventory.Expire(reservationId));

        await harness.PublishAsync(Expired(shop, orderId, reservationId));
        await host.WaitFinishedAsync(1);

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal(("CheckoutFailed", "ReservationExpired"), (order.GetProperty("status").GetString(), order.GetProperty("failureReason").GetString()));
        Assert.Equal(reservationId, await fixture.Database.ScalarAsync<Guid>($"SELECT ReservationId FROM OrderReservations WHERE OrderId = '{orderId}'"));
        Assert.False(await fixture.RunSagaAsync(orderId));
    }

    [Fact]
    public async Task ALateEventAfterCancellation_LeavesTheOrderCancelled_AndEndsTheCompensation()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "late");
        await using var host = harness.Start();
        var (shop, orderId, reservationId) = await AwaitingOrderAsync(host);
        using (var cancelled = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel", factory: host.Factory))
        {
            Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        }

        // The release has not run yet when Inventory's expiry arrives: nothing is left to release.
        var expired = Expired(shop, orderId, reservationId);
        await harness.PublishAsync(expired);
        await host.WaitFinishedAsync(1);

        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal(("Cancelled", "CustomerRequested"), (order.GetProperty("status").GetString(), order.GetProperty("closedReason").GetString()));
        Assert.Equal(["applied"], host.EffectsOf(EventId(expired)));
        Assert.False(await fixture.RunSagaAsync(orderId));
        Assert.Equal(0, fixture.Stubs.Inventory.Releases);

        // A second, later fact about the settled order is a recorded no-op.
        var again = Expired(shop, orderId, reservationId);
        await harness.PublishAsync(again);
        await host.WaitFinishedAsync(2);
        Assert.Equal(["no_op"], host.EffectsOf(EventId(again)));
        Assert.Equal("Cancelled", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task ForeignUnknownAndOtherTenantFacts_AreRecordedNoOps_ThatChangeNoOrder()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "noops");
        await using var host = harness.Start();
        var (shop, orderId, reservationId) = await AwaitingOrderAsync(host);
        var lines = shop.Lines.Select(line => (line.VariantId, line.Quantity)).ToList();

        var foreign = TestEvents.ReservationExpired(shop.Merchant, Guid.CreateVersion7(), "external-reference-42", lines);
        var unreferenced = TestEvents.ReservationExpired(shop.Merchant, Guid.CreateVersion7(), null, lines);
        var unknown = TestEvents.ReservationExpired(shop.Merchant, Guid.CreateVersion7(), $"order-{Guid.CreateVersion7():D}", lines);
        var otherTenant = TestEvents.ReservationExpired(Guid.CreateVersion7(), reservationId, shop.ReservationKey(orderId), lines);
        var otherReservation = TestEvents.ReservationExpired(shop.Merchant, Guid.CreateVersion7(), shop.ReservationKey(orderId), lines);
        JsonObject[] all = [foreign, unreferenced, unknown, otherTenant, otherReservation];
        foreach (var envelope in all)
        {
            await harness.PublishAsync(envelope);
        }

        await host.WaitFinishedAsync(all.Length);

        Assert.Equal(["foreign"], host.EffectsOf(EventId(foreign)));
        Assert.Equal(["foreign"], host.EffectsOf(EventId(unreferenced)));
        Assert.Equal(["unknown_order"], host.EffectsOf(EventId(unknown)));
        Assert.Equal(["other_tenant"], host.EffectsOf(EventId(otherTenant)));
        Assert.Equal(["no_op"], host.EffectsOf(EventId(otherReservation)));
        Assert.Equal(all.Select(EventId).Order(), (await harness.RecordsAsync()).Select(record => record.EventId).Order());
        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task ADuplicateDelivery_IsAppliedOnce_AndPublishesOneOrderExpired()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "duplicate");
        await using var host = harness.Start();
        var (shop, orderId, reservationId) = await AwaitingOrderAsync(host);
        var expired = Expired(shop, orderId, reservationId);

        await harness.PublishAsync(expired);
        await harness.PublishAsync(expired);
        await host.WaitFinishedAsync(2);

        Assert.Equal((1, 1), host.Outcomes());
        Assert.Single(await harness.RecordsAsync());
        var events = harness.OrderEvents(orderId, atLeast: 2);
        Assert.Single(events, envelope => envelope.GetProperty("eventType").GetString() == "OrderExpired");
    }

    [Fact]
    public async Task OtherInventoryEvents_AndUnsupportedOrNonSelectedVersions_AreAcknowledgedWithoutARecord()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "unhandled");
        await using var host = harness.Start();
        var (shop, orderId, reservationId) = await AwaitingOrderAsync(host);

        var created = Expired(shop, orderId, reservationId);
        created["eventType"] = "ReservationCreated";
        var v2Only = Expired(shop, orderId, reservationId);
        (v2Only["eventVersion"], v2Only["publishedVersions"]) = (2, new JsonArray(2));
        var factId = Guid.CreateVersion7();
        var dualV2 = Expired(shop, orderId, reservationId, eventId: factId);
        (dualV2["eventVersion"], dualV2["publishedVersions"]) = (2, new JsonArray(1, 2));
        var dualV1 = Expired(shop, orderId, reservationId, eventId: factId);
        dualV1["publishedVersions"] = new JsonArray(1, 2);

        foreach (var envelope in new[] { created, v2Only, dualV2 })
        {
            await harness.PublishAsync(envelope);
        }

        await host.WaitFinishedAsync(3);
        Assert.Equal((1, 1, 1), (host.Count(ConsumerHost.UnsupportedType), host.Count(ConsumerHost.UnsupportedVersion), host.Count(ConsumerHost.NotSelected)));
        Assert.Empty(await harness.RecordsAsync());
        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());

        // The selected version of the dual-published fact is the one that applies.
        await harness.PublishAsync(dualV1);
        await host.WaitFinishedAsync(4);
        Assert.Equal([(factId, "ReservationExpired", 1)], await harness.RecordsAsync());
        Assert.Equal("Expired", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
    }

    public static TheoryData<string, string> Malformed() => new()
    {
        { "published-versions-empty", "envelope-invalid:publishedVersions" },
        { "version-not-published", "version-not-published" },
        { "payload-without-lines", "payload-invalid:lines" },
        { "status-not-a-token", "payload-invalid:status" },
        { "reference-with-spaces", "payload-invalid:reference" },
        { "no-tenant", "envelope-invalid:tenantId-required" },
        { "header-mismatch", "header-mismatch:event-type" },
        { "not-json", "envelope-not-json" },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task AMalformedMessage_IsDeadLettered_WithItsBytesHeadersAndReason_AndChangesNothing(string defect, string reason)
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "malformed");
        await using var host = harness.Start();
        var (shop, orderId, reservationId) = await AwaitingOrderAsync(host);
        var envelope = Expired(shop, orderId, reservationId);
        var headers = TestEvents.Headers(envelope);
        switch (defect)
        {
            case "published-versions-empty": envelope["publishedVersions"] = new JsonArray(); break;
            case "version-not-published": (envelope["eventVersion"], envelope["publishedVersions"]) = (2, new JsonArray(1)); headers["event-version"] = "2"; break;
            case "payload-without-lines": envelope["payload"]!.AsObject().Remove("lines"); break;
            case "status-not-a-token": envelope["payload"]!["status"] = "expired!"; break;
            case "reference-with-spaces": envelope["payload"]!["reference"] = "order 1"; break;
            case "no-tenant": envelope["tenantId"] = null; break;
            case "header-mismatch": headers["event-type"] = "ReservationReleased"; break;
        }

        var body = defect == "not-json" ? "not json" : envelope.ToJsonString();
        await harness.Source.PublishAsync(shop.Merchant.ToString("D"), body, headers);
        await host.WaitFinishedAsync(1);

        var letter = Assert.Single(harness.DeadLetters.ReadUntil(messages => messages.Count >= 1, ConsumerHarness.Deadline));
        Assert.Equal(body, Encoding.UTF8.GetString(letter.Message.Value));
        Assert.Equal(shop.Merchant.ToString("D"), letter.Message.Key);
        var letterHeaders = letter.Message.Headers.ToDictionary(header => header.Key, header => Encoding.UTF8.GetString(header.GetValueBytes()));
        Assert.Equal(reason, letterHeaders["dlt-reason"]);
        Assert.Equal((harness.GroupId, harness.Source.Name), (letterHeaders["dlt-consumer"], letterHeaders["dlt-source-topic"]));
        Assert.Equal("0", letterHeaders["dlt-source-offset"]);
        Assert.All(headers, header => Assert.Equal(header.Value, letterHeaders[header.Key]));

        Assert.Empty(await harness.RecordsAsync());
        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task AnUnknownStatus_IsLogged_ButTheEventTypeDecidesTheEffect()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "status");
        await using var host = harness.Start();
        var (shop, orderId, reservationId) = await AwaitingOrderAsync(host);

        await harness.PublishAsync(Expired(shop, orderId, reservationId, status: "TimedOut"));
        await host.WaitFinishedAsync(1);

        Assert.Equal("Expired", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
        Assert.Contains(host.Logs.Events, logEvent => logEvent.MessageTemplate.Text.Contains("unknown status", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailingDatabase_BlocksThePartitionAndRetries_NeverDeadLettering_ThenTheLaterMessagesFollowInOrder()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "transient");
        var handler = new TestFactHandler();
        handler.TransientFailuresLeft["first"] = 4;
        await using var host = harness.Start([handler]);
        var tenant = Guid.CreateVersion7();
        var first = TestEvents.TestFact(Guid.CreateVersion7(), 2, [2], "first");
        var second = TestEvents.TestFact(Guid.CreateVersion7(), 2, [2], "second");
        (first["tenantId"], second["tenantId"]) = (tenant.ToString("D"), tenant.ToString("D"));

        await harness.PublishAsync(first);
        await harness.PublishAsync(second);
        await host.WaitFinishedAsync(2);

        Assert.Equal(4, host.Count(ConsumerHost.Transient));
        Assert.Equal(0, host.Count(ConsumerHost.DeadLettered, ConsumerHost.ProcessingFailed));
        Assert.Equal([EventId(first), EventId(second)], (await harness.RecordsAsync()).Select(record => record.EventId));
        Assert.NotNull(await harness.ProjectionAsync(EventId(first)));
    }

    [Fact]
    public async Task APoisonMessage_IsRetriedTheConfiguredTimes_ThenDeadLettered_AndTheNextMessageIsApplied()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "poison");
        var handler = new TestFactHandler();
        handler.FailuresLeft["poison"] = int.MaxValue;
        await using var host = harness.Start([handler]);
        var tenant = Guid.CreateVersion7();
        var poison = TestEvents.TestFact(Guid.CreateVersion7(), 2, [2], "poison");
        var next = TestEvents.TestFact(Guid.CreateVersion7(), 2, [2], "next");
        (poison["tenantId"], next["tenantId"]) = (tenant.ToString("D"), tenant.ToString("D"));

        await harness.PublishAsync(poison);
        await harness.PublishAsync(next);
        await host.WaitFinishedAsync(2);

        Assert.Equal(3, host.Count(ConsumerHost.ProcessingFailed));
        var letter = Assert.Single(harness.DeadLetters.ReadUntil(messages => messages.Count >= 1, ConsumerHarness.Deadline));
        Assert.Equal("processing-failed", Encoding.UTF8.GetString(letter.Message.Headers.GetLastBytes("dlt-reason")));

        // The poison message's transaction rolled back: no record, no effect.
        Assert.Equal([EventId(next)], (await harness.RecordsAsync()).Select(record => record.EventId));
        Assert.Null(await harness.ProjectionAsync(EventId(poison)));
    }

    [Fact]
    public async Task ARestartedConsumer_ContinuesFromItsCommittedOffsets()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "restart");
        var tenant = Guid.CreateVersion7().ToString("D");
        var first = TestEvents.TestFact(Guid.CreateVersion7(), 2, [2], "before");
        var second = TestEvents.TestFact(Guid.CreateVersion7(), 2, [2], "after");
        (first["tenantId"], second["tenantId"]) = (tenant, tenant);

        await harness.PublishAsync(first);
        await using (var before = harness.Start([new TestFactHandler()]))
        {
            await before.WaitFinishedAsync(1);
        }

        Assert.Equal(1, await KafkaTestEnvironment.CommittedAsync(harness.GroupId, harness.Source));

        await harness.PublishAsync(second);
        await using var after = harness.Start([new TestFactHandler()]);
        await after.WaitFinishedAsync(1);

        // The restarted consumer starts after the committed message: it sees only the new one.
        Assert.Equal((1, 0), after.Outcomes());
        Assert.Equal([EventId(first), EventId(second)], (await harness.RecordsAsync()).Select(record => record.EventId));
        using var health = await after.Factory.CreateClient().GetAsync("/health/consumer", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    private async Task<(Shop Shop, Guid OrderId, Guid ReservationId)> AwaitingOrderAsync(ConsumerHost host)
    {
        var shop = Shop.Open(fixture);
        var orderId = await CheckoutAsync(host, shop, HttpStatusCode.Created);
        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(shop.Customer, orderId)).GetProperty("status").GetString());
        return (shop, orderId, fixture.Stubs.Inventory.Find(shop.Merchant, shop.ReservationKey(orderId))!.Value.Id);
    }

    private async Task<Guid> CheckoutAsync(ConsumerHost host, Shop shop, HttpStatusCode expected)
    {
        using var response = await fixture.CheckoutAsync(shop.Customer, shop.CartVersion, factory: host.Factory);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
    }

    private static JsonObject Expired(Shop shop, Guid orderId, Guid reservationId, Guid? eventId = null, string status = "Expired", string correlationId = "corr-consumer-test")
    {
        var envelope = TestEvents.ReservationExpired(shop.Merchant, reservationId, shop.ReservationKey(orderId), shop.Lines.Select(line => (line.VariantId, line.Quantity)), eventId, status);
        (envelope["correlationId"], envelope["causationId"]) = (correlationId, correlationId);
        return envelope;
    }

    private static Guid EventId(JsonObject envelope) => Guid.Parse(envelope["eventId"]!.GetValue<string>());
}

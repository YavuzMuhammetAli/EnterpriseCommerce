using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.Fulfillment.UnitTests.Infrastructure;

namespace EnterpriseCommerce.Checkout.EndToEndTests;

/// <summary>
/// From a confirmed order to a delivered fulfillment (ADR-037 to ADR-039), end to end: a real checkout and payment at
/// Order and Payment, Order's events on the real broker, Fulfillment's consumer, its intake worker calling Order's real
/// snapshot endpoint with a real service token, Fulfillment's public API with real tokens and Tenant &amp; Merchant's
/// verdicts at the HTTP level, and Fulfillment's own events back on the broker. Assertions read the databases and the
/// topic, not only HTTP answers.
/// </summary>
public sealed class FulfillmentScenarioTests(CheckoutFixture fixture) : IClassFixture<CheckoutFixture>
{
    private const string Base = "/api/v1/fulfillment/tenants/";

    [Fact]
    public async Task F01_F09_F13_F14_AConfirmedOrder_IsFulfilledAndDelivered_ThroughTheMerchantAndCustomerApis()
    {
        fixture.RequireAvailable();
        var (tenant, customer, orderId) = await fixture.ConfirmedOrderAsync();
        var (owner, staff) = Members(tenant);

        // 1. Exactly one fulfillment, created from the confirmed order and Order's snapshot.
        var id = await fixture.WaitForFulfillmentAsync(orderId);
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal("Fulfilled", await CheckoutFixture.ScalarAsync<string>(fixture.FulfillmentDatabase, "SELECT State FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId)));
        var root = $"{Base}{tenant}/fulfillments";

        // 2. The merchant lists and views it.
        var list = await Json(await Merchant(owner, HttpMethod.Get, $"{root}?orderId={orderId}"));
        Assert.Equal([id.ToString("D")], list["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
        using var detailResponse = await Merchant(owner, HttpMethod.Get, $"{root}/{id}");
        Assert.Equal("\"1\"", detailResponse.Headers.ETag?.ToString());
        var detail = await Json(detailResponse);
        Assert.Equal(("Pending", orderId.ToString("D"), 1), (detail["status"]!.GetValue<string>(), detail["orderId"]!.GetValue<string>(), detail["lineCount"]!.GetValue<int>()));

        // 3. Preparation and packing.
        Assert.Equal("Preparing", await Step(owner, $"{root}/{id}/preparation", "\"1\""));
        Assert.Equal("Packed", await Step(staff, $"{root}/{id}/packing", "\"2\""));

        // 13. Failed requests persist nothing: a stale tag, an illegal transition and a dispatch without a shipment.
        var before = await State(id);
        using (var stale = await Merchant(owner, HttpMethod.Post, $"{root}/{id}/dispatch", ifMatch: "\"1\""))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        }

        using (var invalid = await Merchant(owner, HttpMethod.Post, $"{root}/{id}/delivery", ifMatch: "\"3\""))
        {
            Assert.Equal(HttpStatusCode.Conflict, invalid.StatusCode);
        }

        using (var noShipment = await Merchant(owner, HttpMethod.Post, $"{root}/{id}/dispatch", ifMatch: "\"3\""))
        {
            Assert.Equal(HttpStatusCode.Conflict, noShipment.StatusCode);
            Assert.EndsWith("shipment-required", (await Json(noShipment))["type"]!.GetValue<string>(), StringComparison.Ordinal);
        }

        Assert.Equal(before, await State(id));

        // 4. The shipment, 5. the dispatch.
        using (var shipment = await Merchant(owner, HttpMethod.Put, $"{root}/{id}/shipment", "{\"carrierName\":\"Example Post\",\"trackingReference\":\"EX123456789\"}", "\"3\""))
        {
            Assert.Equal(HttpStatusCode.OK, shipment.StatusCode);
        }

        Assert.Equal("Shipped", await Step(staff, $"{root}/{id}/dispatch", "\"4\""));

        // 6. Staff cannot confirm the delivery; the owner can.
        using (var denied = await Merchant(staff, HttpMethod.Post, $"{root}/{id}/delivery", ifMatch: "\"5\""))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        Assert.Equal("Delivered", await Step(owner, $"{root}/{id}/delivery", "\"5\""));
        Assert.Equal(6, await Count("SELECT [Version] FROM Fulfillments WHERE Id = @i", ("@i", id)));

        // 7. The customer reads tracking and history, and nothing the merchant keeps private.
        using var customerResponse = await Customer(customer, $"/api/v1/fulfillment/orders/{orderId}");
        Assert.Equal(HttpStatusCode.OK, customerResponse.StatusCode);
        var view = await Json(customerResponse);
        Assert.Equal(["Pending", "Preparing", "Packed", "Shipped", "Delivered"], view["history"]!.AsArray().Select(item => item!["status"]!.GetValue<string>()));
        Assert.Equal(("Delivered", "EX123456789"), (view["shipment"]!["status"]!.GetValue<string>(), view["shipment"]!["trackingReference"]!.GetValue<string>()));
        Assert.DoesNotContain(owner, view.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("productId", view.ToJsonString(), StringComparison.Ordinal);

        // 8. Another tenant's merchant, and 9. another customer.
        var otherTenant = Guid.CreateVersion7();
        var stranger = $"owner-{Guid.NewGuid():N}";
        fixture.SetMember(otherTenant, stranger, "MerchantOwner");
        using (var crossResource = await Merchant(stranger, HttpMethod.Get, $"{Base}{otherTenant}/fulfillments/{id}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, crossResource.StatusCode);
            Assert.EndsWith("fulfillment-not-found", (await Json(crossResource))["type"]!.GetValue<string>(), StringComparison.Ordinal);
        }

        using (var crossTenant = await Merchant(stranger, HttpMethod.Get, $"{root}/{id}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
            Assert.EndsWith("tenant-not-found", (await Json(crossTenant))["type"]!.GetValue<string>(), StringComparison.Ordinal);
        }

        using (var otherCustomer = await Customer($"customer-{Guid.NewGuid():N}", $"/api/v1/fulfillment/orders/{orderId}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, otherCustomer.StatusCode);
        }

        // 14. Three events, in order, keyed by the tenant, valid against the committed schemas.
        List<Confluent.Kafka.ConsumeResult<byte[]?, byte[]>> events = [];
        await CheckoutFixture.EventuallyAsync(
            () =>
            {
                events = fixture.Read(fixture.FulfillmentEventsTopic, id);
                return Task.FromResult(events.Count >= 3);
            },
            "the three fulfillment events are on the topic");
        Assert.Equal(
            ["FulfillmentCreated", "ShipmentDispatched", "FulfillmentDelivered"],
            events.Select(message => JsonDocument.Parse(message.Message.Value).RootElement.GetProperty("eventType").GetString()));
        Assert.All(events, message =>
        {
            Assert.Equal(tenant.ToString("D"), Encoding.UTF8.GetString(message.Message.Key!));
            EventSchemas.AssertValid(Encoding.UTF8.GetString(message.Message.Value));
        });
    }

    [Fact]
    public async Task F10_ACancelledADeclinedAndAnExpiredOrder_CreateNoFulfillment()
    {
        fixture.RequireAvailable();

        // Cancelled for real: awaiting payment, then cancelled by the customer.
        var (merchant, customer, cartVersion, _) = fixture.OpenShop();
        var cancelled = await fixture.CheckoutAsync(customer, cartVersion);
        using (var cancel = await fixture.SendAsync(customer, HttpMethod.Post, $"/api/v1/orders/{cancelled}/cancel"))
        {
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        }

        // Declined for real: the order fails and never becomes confirmed.
        var (_, declinedCustomer, declinedCart, _) = fixture.OpenShop();
        var declined = await fixture.CheckoutAsync(declinedCustomer, declinedCart);
        using (await fixture.PayAsync(declinedCustomer, declined, "sim-decline"))
        {
        }

        await fixture.WaitForOrderAsync(declinedCustomer, declined, "CheckoutFailed");

        // Expired: the payment window is too long to wait for here, so Order's closure fact is injected as its producer writes it.
        var expired = Guid.CreateVersion7();
        var expiredEvent = Closure("OrderExpired", expired, merchant);
        await fixture.PublishAsync(fixture.OrderEventsTopic, merchant.ToString("D"), expiredEvent.ToJsonString());

        // Past every one of those facts: the consumer processed the cancellation and the expiry.
        var cancelledEventId = EventIdOf(fixture.Read(fixture.OrderEventsTopic, cancelled), "OrderCancelled");
        await Processed(cancelledEventId);
        await Processed(Guid.Parse(expiredEvent["eventId"]!.GetValue<string>()));
        await MarkerAsync(merchant);

        foreach (var order in new[] { cancelled, declined, expired })
        {
            Assert.Equal(0, await Count("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", order)));
        }

        Assert.Equal("Closed", await CheckoutFixture.ScalarAsync<string>(fixture.FulfillmentDatabase, "SELECT State FROM OrderIntakes WHERE OrderId = @o", ("@o", cancelled)));
        Assert.Equal("Closed", await CheckoutFixture.ScalarAsync<string>(fixture.FulfillmentDatabase, "SELECT State FROM OrderIntakes WHERE OrderId = @o", ("@o", expired)));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM OrderIntakes WHERE OrderId = @o", ("@o", declined)));
    }

    [Fact]
    public async Task F11_ADuplicateDelivery_CreatesOneFulfillment_AndOneEvent()
    {
        fixture.RequireAvailable();
        var (tenant, _, orderId) = await fixture.ConfirmedOrderAsync();
        var id = await fixture.WaitForFulfillmentAsync(orderId);

        var republished = await fixture.RepublishAsync(fixture.OrderEventsTopic, orderId);
        Assert.True(republished >= 2, "The order's confirmation and its earlier events were republished.");
        await MarkerAsync(tenant);

        Assert.Equal(1, await Count("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM OrderIntakes WHERE OrderId = @o", ("@o", orderId)));
        Assert.Equal(1, await OutboxCount(id, "FulfillmentCreated"));
        Assert.Equal(1, await Count("SELECT [Version] FROM Fulfillments WHERE Id = @i", ("@i", id)));
    }

    [Fact]
    public async Task F12_ADispatchedFulfillment_IsNeverCancelled_ByALateClosure()
    {
        fixture.RequireAvailable();
        var (tenant, _, orderId) = await fixture.ConfirmedOrderAsync();
        var (owner, _) = Members(tenant);
        var id = await fixture.WaitForFulfillmentAsync(orderId);
        var root = $"{Base}{tenant}/fulfillments/{id}";
        await Step(owner, $"{root}/preparation", "\"1\"");
        await Step(owner, $"{root}/packing", "\"2\"");
        using (var shipment = await Merchant(owner, HttpMethod.Put, $"{root}/shipment", "{\"carrierName\":\"Example Post\"}", "\"3\""))
        {
            Assert.Equal(HttpStatusCode.OK, shipment.StatusCode);
        }

        Assert.Equal("Shipped", await Step(owner, $"{root}/dispatch", "\"4\""));

        var closure = Closure("OrderCancelled", orderId, tenant);
        await fixture.PublishAsync(fixture.OrderEventsTopic, tenant.ToString("D"), closure.ToJsonString());
        await Processed(Guid.Parse(closure["eventId"]!.GetValue<string>()));

        Assert.Equal("Shipped", await CheckoutFixture.ScalarAsync<string>(fixture.FulfillmentDatabase, "SELECT [Status] FROM Fulfillments WHERE Id = @i", ("@i", id)));
        Assert.True(await CheckoutFixture.ScalarAsync<bool>(fixture.FulfillmentDatabase, "SELECT InterventionRequired FROM Fulfillments WHERE Id = @i", ("@i", id)));
        Assert.Equal(0, await OutboxCount(id, "FulfillmentCancelled"));
        var detail = await Json(await Merchant(owner, HttpMethod.Get, root));
        Assert.True(detail["interventionRequired"]!.GetValue<bool>());
        Assert.DoesNotContain(
            fixture.Read(fixture.FulfillmentEventsTopic, id),
            message => JsonDocument.Parse(message.Message.Value).RootElement.GetProperty("eventType").GetString() == "FulfillmentCancelled");
    }

    [Fact]
    public async Task F15_WithoutAVerdictFromTenantAndMerchant_MerchantRequestsAnswer503_AndNothingIsWritten()
    {
        fixture.RequireAvailable();
        var (tenant, _, orderId) = await fixture.ConfirmedOrderAsync();
        var (owner, _) = Members(tenant);
        var id = await fixture.WaitForFulfillmentAsync(orderId);
        var before = await State(id);

        fixture.MembershipDown = true;
        try
        {
            using var response = await Merchant(owner, HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/preparation", ifMatch: "\"1\"");

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally
        {
            fixture.MembershipDown = false;
        }

        Assert.Equal(before, await State(id));
    }

    [Fact]
    public async Task F16_AnIntakeSurvivesARestart_AndTheConsumerCatchesUpAfterOne()
    {
        fixture.RequireAvailable();

        // Phase 1: the consumer runs but the intake worker does not. The intake is recorded and waits, durably.
        await fixture.RestartFulfillmentAsync(builder => builder.UseSetting("Fulfillment:Intake:Enabled", "false"));
        var (tenant, _, firstOrder) = await fixture.ConfirmedOrderAsync();
        await CheckoutFixture.EventuallyAsync(
            async () => await Count("SELECT COUNT(*) FROM OrderIntakes WHERE OrderId = @o AND State = 'AwaitingSnapshot'", ("@o", firstOrder)) == 1,
            "the intake is recorded");
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", firstOrder)));

        // Phase 2: nothing consumes while the order is confirmed (the host is down, as in a deployment).
        await fixture.RestartFulfillmentAsync(builder =>
        {
            builder.UseSetting("Fulfillment:Intake:Enabled", "false");
            builder.UseSetting("Fulfillment:Consumer:Enabled", "false");
        });
        var (_, _, secondOrder) = await fixture.ConfirmedOrderAsync();
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM OrderIntakes WHERE OrderId = @o", ("@o", secondOrder)));

        // Phase 3: a normal host. The intake of the first order completes, and the consumer reads the missed confirmation.
        await fixture.RestartFulfillmentAsync();
        var first = await fixture.WaitForFulfillmentAsync(firstOrder);
        var second = await fixture.WaitForFulfillmentAsync(secondOrder);

        Assert.NotEqual(first, second);
        Assert.Equal(1, await OutboxCount(first, "FulfillmentCreated"));
        Assert.Equal(1, await OutboxCount(second, "FulfillmentCreated"));
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", firstOrder)));
        await MarkerAsync(tenant);
    }

    // ---- helpers ----

    private (string Owner, string Staff) Members(Guid tenant)
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        var staff = $"staff-{Guid.NewGuid():N}";
        fixture.SetMember(tenant, owner, "MerchantOwner");
        fixture.SetMember(tenant, staff, "MerchantStaff");
        return (owner, staff);
    }

    private Task<HttpResponseMessage> Merchant(string subject, HttpMethod method, string path, string? json = null, string? ifMatch = null) =>
        fixture.FulfillmentAsync(subject, null, method, path, json, ifMatch);

    private Task<HttpResponseMessage> Customer(string subject, string path) =>
        fixture.FulfillmentAsync(null, subject, HttpMethod.Get, path);

    private async Task<string> Step(string subject, string path, string etag)
    {
        using var response = await Merchant(subject, HttpMethod.Post, path, ifMatch: etag);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await Json(response))["status"]!.GetValue<string>();
    }

    private static async Task<JsonObject> Json(HttpResponseMessage response)
    {
        using (response)
        {
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!.AsObject();
        }
    }

    private static Task<int> CountIn(string database, string sql, params (string Name, object Value)[] parameters) =>
        CheckoutFixture.ScalarAsync<int>(database, sql, parameters);

    private Task<int> Count(string sql, params (string Name, object Value)[] parameters) => CountIn(fixture.FulfillmentDatabase, sql, parameters);

    private Task<int> OutboxCount(Guid fulfillmentId, string eventType) =>
        Count("SELECT COUNT(*) FROM OutboxMessages WHERE EventType = @t AND Envelope LIKE '%' + CONVERT(varchar(36), @i) + '%'", ("@t", eventType), ("@i", fulfillmentId));

    /// <summary>Version, status, history rows and outbox rows of a fulfillment: a failed request changes none of them.</summary>
    private async Task<(int Version, string Status, int History, int Outbox)> State(Guid id) => (
        await Count("SELECT [Version] FROM Fulfillments WHERE Id = @i", ("@i", id)),
        await CheckoutFixture.ScalarAsync<string>(fixture.FulfillmentDatabase, "SELECT [Status] FROM Fulfillments WHERE Id = @i", ("@i", id)),
        await Count("SELECT COUNT(*) FROM FulfillmentTransitions WHERE FulfillmentId = @i", ("@i", id)),
        await Count("SELECT COUNT(*) FROM OutboxMessages WHERE Envelope LIKE '%' + CONVERT(varchar(36), @i) + '%'", ("@i", id)));

    private Task Processed(Guid eventId) =>
        CheckoutFixture.EventuallyAsync(async () => await Count("SELECT COUNT(*) FROM ProcessedEvents WHERE EventId = @e", ("@e", eventId)) >= 1, $"Fulfillment's consumer processed event {eventId}");

    /// <summary>
    /// Publishes a closure of an unknown order on the tenant's key (one partition, so after everything published before
    /// it) and waits until it is processed: the consumer has caught up past all earlier messages of that key.
    /// </summary>
    private async Task MarkerAsync(Guid tenant)
    {
        var marker = Closure("OrderExpired", Guid.CreateVersion7(), tenant);
        await fixture.PublishAsync(fixture.OrderEventsTopic, tenant.ToString("D"), marker.ToJsonString());
        await Processed(Guid.Parse(marker["eventId"]!.GetValue<string>()));
    }

    private static Guid EventIdOf(List<Confluent.Kafka.ConsumeResult<byte[]?, byte[]>> messages, string eventType) =>
        messages
            .Select(message => JsonDocument.Parse(message.Message.Value).RootElement)
            .Where(element => element.GetProperty("eventType").GetString() == eventType)
            .Select(element => element.GetProperty("eventId").GetGuid())
            .Single();

    /// <summary>Order's <c>OrderCancelled</c> or <c>OrderExpired</c> v1 envelope (ORDER_EVENTS.md).</summary>
    private static JsonObject Closure(string eventType, Guid orderId, Guid tenant) => new()
    {
        ["eventId"] = Guid.CreateVersion7().ToString("D"),
        ["eventType"] = eventType,
        ["eventVersion"] = 1,
        ["publishedVersions"] = new JsonArray(1),
        ["producer"] = "order",
        ["aggregateId"] = orderId.ToString("D"),
        ["tenantId"] = tenant.ToString("D"),
        ["occurredAtUtc"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
        ["correlationId"] = "corr-e2e-closure",
        ["causationId"] = "corr-e2e-closure",
        ["payload"] = new JsonObject
        {
            ["orderNumber"] = "EC-0000000042",
            ["status"] = eventType == "OrderCancelled" ? "Cancelled" : "Expired",
            ["reason"] = eventType == "OrderCancelled" ? "CustomerRequested" : "PaymentWindowElapsed",
            ["orderVersion"] = 3,
        },
    };
}

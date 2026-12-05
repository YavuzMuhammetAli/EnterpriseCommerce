using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Infrastructure.Messaging;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Order.IntegrationTests.Api;

/// <summary>
/// The internal fulfillment snapshot (ADR-038 section 1, ORDER_API_CONTRACT.md section 8): its service policy (audience,
/// scope, allow-list), its three answers, and what it carries. It is the only internal endpoint of Order.
/// </summary>
public sealed class FulfillmentSnapshotApiTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    private static string PathOf(Guid orderId) => $"/internal/v1/orders/{orderId}/fulfillment-snapshot";

    [Fact]
    public async Task ARequestWithoutAToken_Is401()
    {
        using var response = await fixture.SendWithTokenAsync(null, HttpMethod.Get, PathOf(Guid.CreateVersion7()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    public static TheoryData<string, HttpStatusCode> Refusals() => new()
    {
        { "customer user token", HttpStatusCode.Forbidden },
        { "customer token claiming the service audience", HttpStatusCode.Forbidden },
        { "wrong scope", HttpStatusCode.Forbidden },
        { "no scope", HttpStatusCode.Forbidden },
        { "client not allow-listed", HttpStatusCode.Forbidden },
        { "service principal that is not a svc client", HttpStatusCode.Forbidden },
        { "wrong service audience", HttpStatusCode.Unauthorized },
        { "merchant audience", HttpStatusCode.Unauthorized },
        { "expired", HttpStatusCode.Unauthorized },
        { "unknown key", HttpStatusCode.Unauthorized },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task AnyOtherCaller_IsRefused_AndNothingIsRead(string kind, HttpStatusCode expected)
    {
        var token = kind switch
        {
            "customer user token" => fixture.CustomerToken("someone"),
            "customer token claiming the service audience" => fixture.Tokens.CreateToken(TokenSpec.Customer("someone") with { Audiences = ["order-api"], Scope = "svc.order.fulfillment-snapshots" }),
            "wrong scope" => fixture.FulfillmentToken(scope: "svc.inventory.reservations"),
            "no scope" => fixture.Tokens.CreateToken(new TokenSpec { Subject = "svc-fulfillment", ClientId = "svc-fulfillment", PrincipalType = "service", Audiences = ["order-api"], Scope = null }),
            "client not allow-listed" => fixture.FulfillmentToken(client: "svc-other"),
            "service principal that is not a svc client" => fixture.FulfillmentToken(client: "fulfillment"),
            "wrong service audience" => fixture.FulfillmentToken(audience: "payment-api"),
            "merchant audience" => fixture.FulfillmentToken(audience: TestTokenIssuer.MerchantAudience),
            "expired" => fixture.Tokens.CreateToken(new TokenSpec { Subject = "svc-fulfillment", ClientId = "svc-fulfillment", PrincipalType = "service", Audiences = ["order-api"], Scope = "svc.order.fulfillment-snapshots", ExpiresIn = TimeSpan.FromMinutes(-5) }),
            "unknown key" => fixture.Tokens.CreateToken(new TokenSpec { Subject = "svc-fulfillment", ClientId = "svc-fulfillment", PrincipalType = "service", Audiences = ["order-api"], Scope = "svc.order.fulfillment-snapshots", SignWithUnknownKey = true }),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        using var response = await fixture.SendWithTokenAsync(token, HttpMethod.Get, PathOf(Guid.CreateVersion7()));

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task AnEmptyAllowList_DeniesEvenAFullyScopedServiceToken()
    {
        await using var factory = fixture.CreateFactory(allowFulfillmentClient: false);

        using var response = await fixture.SendWithTokenAsync(fixture.FulfillmentToken(), HttpMethod.Get, PathOf(Guid.CreateVersion7()), factory: factory);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("svc-")]
    [InlineData("bff-storefront")]
    [InlineData("")]
    public async Task AnAllowListEntryThatIsNotASvcClient_RefusesTheStartup(string entry)
    {
        await using var factory = fixture.CreateFactory(builder => builder.UseSetting("Order:FulfillmentSnapshots:AllowedClientIds:1", entry));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("AllowedClientIds", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownOrder_Is404_AndNoStore()
    {
        using var response = await fixture.SendWithTokenAsync(fixture.FulfillmentToken(), HttpMethod.Get, PathOf(Guid.CreateVersion7()));

        await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.NotFound, "order-not-found");
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task AnOrderThatIsNotConfirmed_Is409_InEveryOtherStatus()
    {
        fixture.RequireAvailable();
        var awaiting = Shop.Open(fixture);
        var awaitingId = (await awaiting.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var failed = Shop.Open(fixture, quantity: 5, stock: 1);
        var failedId = (await failed.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var cancelled = Shop.Open(fixture);
        var cancelledId = (await cancelled.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using (var cancel = await fixture.SendAsync(cancelled.Customer, HttpMethod.Post, $"/api/v1/orders/{cancelledId}/cancel"))
        {
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        }

        foreach (var (orderId, status) in new[] { (awaitingId, "AwaitingPayment"), (failedId, "CheckoutFailed"), (cancelledId, "Cancelled") })
        {
            using var response = await fixture.SendWithTokenAsync(fixture.FulfillmentToken(), HttpMethod.Get, PathOf(orderId));

            await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.Conflict, "order-not-confirmed");
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal(status, await fixture.Database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'"));
        }
    }

    [Fact]
    public async Task AConfirmedOrder_Is200_WithItsLinesAndSubject_AndNothingFinancial()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture, prices: [19.99m, 5.50m], quantity: 3);
        var (orderId, order) = await ConfirmAsync(shop);

        using var response = await fixture.SendWithTokenAsync(fixture.FulfillmentToken(), HttpMethod.Get, PathOf(orderId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var snapshot = await OrderApiFixture.ReadAsync(response);
        Assert.Equal(
            (orderId, shop.Merchant, order.GetProperty("orderNumber").GetString(), shop.Customer, "EUR", order.GetProperty("version").GetInt32()),
            (
                snapshot.GetProperty("orderId").GetGuid(),
                snapshot.GetProperty("tenantId").GetGuid(),
                snapshot.GetProperty("orderNumber").GetString(),
                snapshot.GetProperty("customerSubject").GetString(),
                snapshot.GetProperty("currency").GetString(),
                snapshot.GetProperty("orderVersion").GetInt32()));

        var confirmedAt = order.GetProperty("history").EnumerateArray().Single(change => change.GetProperty("status").GetString() == "Confirmed").GetProperty("at").GetDateTimeOffset();
        Assert.Equal(confirmedAt, snapshot.GetProperty("confirmedAtUtc").GetDateTimeOffset());

        var expected = order.GetProperty("lines").EnumerateArray().ToList();
        var lines = snapshot.GetProperty("lines").EnumerateArray().ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal([1, 2], lines.Select(line => line.GetProperty("lineNumber").GetInt32()));
        for (var i = 0; i < lines.Count; i++)
        {
            Assert.Equal(
                (expected[i].GetProperty("productId").GetGuid(), expected[i].GetProperty("variantId").GetGuid(), expected[i].GetProperty("sku").GetString(), expected[i].GetProperty("name").GetString(), 3),
                (lines[i].GetProperty("productId").GetGuid(), lines[i].GetProperty("variantId").GetGuid(), lines[i].GetProperty("sku").GetString(), lines[i].GetProperty("name").GetString(), lines[i].GetProperty("quantity").GetInt32()));
            Assert.Equal(expected[i].GetProperty("options").GetRawText(), lines[i].GetProperty("options").GetRawText());
        }

        // What it omits on purpose (ADR-038 section 1): no price, total, payment, reservation or idempotency data.
        var body = snapshot.GetRawText();
        foreach (var forbidden in new[] { "unitPrice", "lineTotal", "total", "subtotal", "payment", "reservation", "idempotency", "imageUrl", "image" })
        {
            Assert.DoesNotContain($"\"{forbidden}\"", body, StringComparison.OrdinalIgnoreCase);
        }

        // Immutable: a repeated read is identical.
        using var again = await fixture.SendWithTokenAsync(fixture.FulfillmentToken(), HttpMethod.Get, PathOf(orderId));
        Assert.Equal(body, (await OrderApiFixture.ReadAsync(again)).GetRawText());
    }

    private async Task<(Guid OrderId, JsonElement Order)> ConfirmAsync(Shop shop)
    {
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using (var pay = await fixture.SendAsync(shop.Customer, HttpMethod.Post, $"/api/v1/orders/{orderId}/payment", new { paymentMethod = "sim-approve" }))
        {
            Assert.Equal(HttpStatusCode.Accepted, pay.StatusCode);
        }

        var paymentId = fixture.Stubs.Payment.PaymentOf(orderId)!.Value;
        var order = await fixture.GetOrderAsync(shop.Customer, orderId);
        var total = order.GetProperty("total").GetProperty("amount").GetDecimal();
        var succeeded = TestEvents.Envelope("payment", "PaymentSucceeded", 1, [1], paymentId, shop.Merchant, new JsonObject
        {
            ["orderId"] = orderId.ToString("D"),
            ["orderNumber"] = order.GetProperty("orderNumber").GetString(),
            ["amount"] = new JsonObject { ["amount"] = total, ["currency"] = "EUR" },
            ["succeededAtUtc"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
            ["paymentVersion"] = 2,
        }, correlationId: "corr-payment-result");

        Assert.True(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(succeeded.ToJsonString()), new Dictionary<string, string>(), out var read, out var failure), failure);
        var handler = fixture.Factory.Services.GetKeyedServices<IIntegrationEventHandler<OrderDbContext>>(OrderPaymentConsumer.Profile.Key).Single(candidate => candidate.EventType == read!.EventType);
        await fixture.Factory.Services.GetRequiredService<SqlInboxStore<OrderDbContext>>().ApplyAsync(new ConsumedFact(read!, OrderPaymentConsumer.GroupId), handler, TestContext.Current.CancellationToken);
        Assert.True(await fixture.RunSagaAsync(orderId));

        var confirmed = await fixture.GetOrderAsync(shop.Customer, orderId);
        Assert.Equal("Confirmed", confirmed.GetProperty("status").GetString());
        return (orderId, confirmed);
    }
}

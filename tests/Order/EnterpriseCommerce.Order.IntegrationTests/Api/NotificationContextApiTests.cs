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
/// The internal notification context (ADR-043 section 1, ORDER_API_CONTRACT.md section 8): its service policy (audience,
/// scope, allow-list), its two answers, the order in any status, what it carries and what it omits.
/// </summary>
public sealed class NotificationContextApiTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    private static string PathOf(Guid orderId) => $"/internal/v1/orders/{orderId}/notification-context";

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
        { "the fulfillment snapshot scope", HttpStatusCode.Forbidden },
        { "no scope", HttpStatusCode.Forbidden },
        { "client not allow-listed", HttpStatusCode.Forbidden },
        { "the fulfillment client", HttpStatusCode.Forbidden },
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
            "customer token claiming the service audience" => fixture.Tokens.CreateToken(TokenSpec.Customer("someone") with { Audiences = ["order-api"], Scope = "svc.order.notification-context" }),
            "wrong scope" => fixture.NotificationToken(scope: "svc.inventory.reservations"),
            "the fulfillment snapshot scope" => fixture.NotificationToken(scope: "svc.order.fulfillment-snapshots"),
            "no scope" => fixture.Tokens.CreateToken(new TokenSpec { Subject = "svc-notification", ClientId = "svc-notification", PrincipalType = "service", Audiences = ["order-api"], Scope = null }),
            "client not allow-listed" => fixture.NotificationToken(client: "svc-other"),
            "the fulfillment client" => fixture.NotificationToken(client: OrderApiFixture.FulfillmentClient),
            "service principal that is not a svc client" => fixture.NotificationToken(client: "notification"),
            "wrong service audience" => fixture.NotificationToken(audience: "payment-api"),
            "merchant audience" => fixture.NotificationToken(audience: TestTokenIssuer.MerchantAudience),
            "expired" => fixture.Tokens.CreateToken(new TokenSpec { Subject = "svc-notification", ClientId = "svc-notification", PrincipalType = "service", Audiences = ["order-api"], Scope = "svc.order.notification-context", ExpiresIn = TimeSpan.FromMinutes(-5) }),
            "unknown key" => fixture.Tokens.CreateToken(new TokenSpec { Subject = "svc-notification", ClientId = "svc-notification", PrincipalType = "service", Audiences = ["order-api"], Scope = "svc.order.notification-context", SignWithUnknownKey = true }),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        using var response = await fixture.SendWithTokenAsync(token, HttpMethod.Get, PathOf(Guid.CreateVersion7()));

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task TheNotificationClient_IsNotLetIntoTheFulfillmentSnapshot_AndTheOtherWayAround()
    {
        var orderId = Guid.CreateVersion7();

        using var snapshot = await fixture.SendWithTokenAsync(fixture.NotificationToken(scope: "svc.order.fulfillment-snapshots"), HttpMethod.Get, $"/internal/v1/orders/{orderId}/fulfillment-snapshot");
        using var context = await fixture.SendWithTokenAsync(fixture.FulfillmentToken(scope: "svc.order.notification-context"), HttpMethod.Get, PathOf(orderId));

        Assert.Equal(HttpStatusCode.Forbidden, snapshot.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, context.StatusCode);
    }

    [Fact]
    public async Task AnEmptyAllowList_DeniesEvenAFullyScopedServiceToken()
    {
        await using var factory = fixture.CreateFactory(allowNotificationClient: false);

        using var response = await fixture.SendWithTokenAsync(fixture.NotificationToken(), HttpMethod.Get, PathOf(Guid.CreateVersion7()), factory: factory);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("svc-")]
    [InlineData("bff-storefront")]
    [InlineData("")]
    public async Task AnAllowListEntryThatIsNotASvcClient_RefusesTheStartup(string entry)
    {
        await using var factory = fixture.CreateFactory(builder => builder.UseSetting("Order:NotificationContexts:AllowedClientIds:1", entry));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("AllowedClientIds", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownOrder_Is404_AndNoStore()
    {
        fixture.RequireAvailable();

        using var response = await fixture.SendWithTokenAsync(fixture.NotificationToken(), HttpMethod.Get, PathOf(Guid.CreateVersion7()));

        await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.NotFound, "order-not-found");
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task AnOrderInAnyStatus_Is200_WithTheContextOnly_AndNoStore()
    {
        fixture.RequireAvailable();
        var awaiting = Shop.Open(fixture, prices: [19.99m, 5.50m], quantity: 3);
        var awaitingId = (await awaiting.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var failed = Shop.Open(fixture, quantity: 5, stock: 1);
        var failedId = (await failed.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var cancelled = Shop.Open(fixture);
        var cancelledId = (await cancelled.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        using (var cancel = await fixture.SendAsync(cancelled.Customer, HttpMethod.Post, $"/api/v1/orders/{cancelledId}/cancel"))
        {
            Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        }

        var confirmed = Shop.Open(fixture);
        var (confirmedId, _) = await ConfirmAsync(confirmed);

        // Pending and Expired have no cheap route through the saga: the status column is set directly, which is all the read model reads.
        var expired = Shop.Open(fixture);
        var expiredId = (await expired.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await fixture.Database.ScalarAsync<int>($"UPDATE Orders SET Status = 'Expired' WHERE Id = '{expiredId}'; SELECT @@ROWCOUNT;");
        var pending = Shop.Open(fixture);
        var pendingId = (await pending.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await fixture.Database.ScalarAsync<int>($"UPDATE Orders SET Status = 'Pending' WHERE Id = '{pendingId}'; SELECT @@ROWCOUNT;");

        var cases = new[]
        {
            (awaitingId, awaiting, "AwaitingPayment"),
            (failedId, failed, "CheckoutFailed"),
            (cancelledId, cancelled, "Cancelled"),
            (confirmedId, confirmed, "Confirmed"),
            (expiredId, expired, "Expired"),
            (pendingId, pending, "Pending"),
        };

        foreach (var (orderId, shop, status) in cases)
        {
            using var response = await fixture.SendWithTokenAsync(fixture.NotificationToken(), HttpMethod.Get, PathOf(orderId));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            var body = await OrderApiFixture.ReadAsync(response);
            var stored = await fixture.Database.ScalarAsync<string>($"SELECT Status FROM Orders WHERE Id = '{orderId}'");
            Assert.Equal(status, stored);
            Assert.Equal(
                (orderId, shop.Merchant, shop.Customer, status, "EUR"),
                (body.GetProperty("orderId").GetGuid(), body.GetProperty("tenantId").GetGuid(), body.GetProperty("customerSubject").GetString(), body.GetProperty("status").GetString(), body.GetProperty("currency").GetString()));
            Assert.Equal(
                (await fixture.Database.ScalarAsync<string>($"SELECT OrderNumber FROM Orders WHERE Id = '{orderId}'"), await fixture.Database.ScalarAsync<int>($"SELECT LineCount FROM Orders WHERE Id = '{orderId}'"), await fixture.Database.ScalarAsync<decimal>($"SELECT Total FROM Orders WHERE Id = '{orderId}'")),
                (body.GetProperty("orderNumber").GetString(), body.GetProperty("lineCount").GetInt32(), body.GetProperty("total").GetDecimal()));

            // What it omits on purpose (ADR-043 section 1): the lines, every price per line, the payment, the reservation and the idempotency data.
            Assert.Equal(
                ["currency", "customerSubject", "lineCount", "orderId", "orderNumber", "status", "tenantId", "total"],
                body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        }

    }

    [Fact]
    public async Task TheCustomerSubject_IsNeverLogged()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var orderId = (await shop.CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid();

        using var response = await fixture.SendWithTokenAsync(fixture.NotificationToken(), HttpMethod.Get, PathOf(orderId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(fixture.Logs.AllText(), text => text.Contains(shop.Customer, StringComparison.Ordinal));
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

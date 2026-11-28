using System.Net;
using System.Text.Json;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Order.IntegrationTests.Api;

/// <summary>
/// Checkout on the real host and SQL Server, with the contract-shaped stubs of Cart, Catalog and Inventory (ADR-031
/// section 3, ORDER_API_CONTRACT.md section 3): the accepted path, idempotency, the cart hand-off, Catalog's
/// authority over prices, and Inventory's definitive answers.
/// </summary>
public sealed class CheckoutApiTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACheckout_CreatesAnOrderAwaitingPayment_WithServerSideTotals_OneReservation_AndAClearedCart()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture, [19.99m, 5m], quantity: 3);

        using var response = await shop.CheckoutAsync();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var order = await OrderApiFixture.ReadAsync(response);
        var orderId = order.GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/orders/{orderId:D}", response.Headers.Location?.OriginalString);
        Assert.Equal($"\"{order.GetProperty("version").GetInt32()}\"", response.Headers.ETag?.Tag);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(("AwaitingPayment", 2, "EUR"), (order.GetProperty("status").GetString(), order.GetProperty("lineCount").GetInt32(), order.GetProperty("currency").GetString()));
        Assert.Equal([59.97m, 15m], order.GetProperty("lines").EnumerateArray().Select(line => line.GetProperty("lineTotal").GetProperty("amount").GetDecimal()));
        Assert.Equal((74.97m, 74.97m), (order.GetProperty("subtotal").GetProperty("amount").GetDecimal(), order.GetProperty("total").GetProperty("amount").GetDecimal()));
        Assert.Equal(["Pending", "AwaitingPayment"], order.GetProperty("history").EnumerateArray().Select(change => change.GetProperty("status").GetString()));
        Assert.Matches("^EC-[0-9]{10}$", order.GetProperty("orderNumber").GetString());
        Assert.False(order.TryGetProperty("reservation", out _), "No reservation detail is public.");

        var reservation = fixture.Stubs.Inventory.Find(shop.Merchant, shop.ReservationKey(orderId))!.Value;
        Assert.Equal(("Active", reservation.ExpiresAt), (reservation.Status, order.GetProperty("paymentDueAt").GetDateTimeOffset()));
        Assert.Equal((97, 97), (shop.Available(0), shop.Available(1)));
        Assert.Equal(0, fixture.Stubs.Cart.ItemCount(shop.Customer));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE EventType = 'OrderAwaitingPayment' AND JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'"));
    }

    [Fact]
    public async Task TheSameKeyAndBody_ReturnsTheSameOrderInItsCurrentState_WithoutCallingAnyService()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var key = Guid.NewGuid().ToString("D");
        var first = await shop.CheckoutAsync(HttpStatusCode.Created, key);
        var creates = fixture.Stubs.Inventory.Creates;
        var completions = fixture.Stubs.Cart.Completions;

        var replay = await shop.CheckoutAsync(HttpStatusCode.OK, key);

        Assert.Equal(first.GetProperty("id").GetGuid(), replay.GetProperty("id").GetGuid());
        Assert.Equal("AwaitingPayment", replay.GetProperty("status").GetString());
        Assert.Equal((creates, completions), (fixture.Stubs.Inventory.Creates, fixture.Stubs.Cart.Completions));
        Assert.Equal(1, await OrdersOfAsync(shop.Customer));
    }

    [Fact]
    public async Task TheSameKeyWithAnotherBody_Is422_AndAnotherCustomersSameKey_IsIndependent()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var key = Guid.NewGuid().ToString("D");
        await shop.CheckoutAsync(HttpStatusCode.Created, key);

        using (var reused = await fixture.CheckoutAsync(shop.Customer, shop.CartVersion + 7, key))
        {
            await OrderApiFixture.AssertProblemAsync(reused, HttpStatusCode.UnprocessableEntity, "idempotency-key-reused");
        }

        var other = Shop.Open(fixture);
        await other.CheckoutAsync(HttpStatusCode.Created, key);
        Assert.Equal((1, 1), (await OrdersOfAsync(shop.Customer), await OrdersOfAsync(other.Customer)));
    }

    [Fact]
    public async Task ConcurrentRequestsWithOneKey_CreateOneOrderAndOneReservation()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture, stock: 1000);
        var key = Guid.NewGuid().ToString("D");

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => shop.CheckoutAsync(key)));

        var ids = new HashSet<Guid>();
        foreach (var response in responses)
        {
            using (response)
            {
                Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.Accepted or HttpStatusCode.OK, response.StatusCode.ToString());
                ids.Add((await OrderApiFixture.ReadAsync(response)).GetProperty("id").GetGuid());
            }
        }

        var orderId = Assert.Single(ids);
        Assert.Equal(1, await OrdersOfAsync(shop.Customer));
        Assert.Equal(1, fixture.Stubs.Inventory.CountFor(shop.Merchant, shop.ReservationKey(orderId)));
        Assert.Equal(998, shop.Available());
    }

    [Fact]
    public async Task OneCartVersion_CheckedOutConcurrentlyWithDifferentKeys_CreatesOneOrder()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture, stock: 1000);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => shop.CheckoutAsync()));

        var created = 0;
        foreach (var response in responses)
        {
            using (response)
            {
                if (response.StatusCode is HttpStatusCode.Created or HttpStatusCode.Accepted)
                {
                    created++;
                    continue;
                }

                // The losers lost on the cart claim, or found the cart already cleared (a newer version without lines).
                var type = (await OrderApiFixture.ReadAsync(response)).GetProperty("type").GetString();
                Assert.Contains(type, new[]
                {
                    "https://errors.enterprisecommerce.example/order/cart-already-checked-out",
                    "https://errors.enterprisecommerce.example/order/cart-version-mismatch",
                    "https://errors.enterprisecommerce.example/order/cart-empty",
                });
            }
        }

        Assert.Equal(1, created);
        Assert.Equal(1, await OrdersOfAsync(shop.Customer));
        Assert.Equal(998, shop.Available());
    }

    [Fact]
    public async Task AChangedCart_Is409WithItsCurrentVersion_AndStoresNothing()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);

        using var response = await fixture.CheckoutAsync(shop.Customer, shop.CartVersion + 1);

        var problem = await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.Conflict, "cart-version-mismatch");
        Assert.Equal(shop.CartVersion, problem.GetProperty("currentVersion").GetInt32());
        Assert.Equal(0, await OrdersOfAsync(shop.Customer));
    }

    [Fact]
    public async Task AnEmptyCart_Is422()
    {
        using var response = await fixture.CheckoutAsync(OrderApiFixture.NewCustomer(), 1);

        await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "cart-empty");
    }

    [Fact]
    public async Task ACartLineCartMarksUnavailable_Is409_WithItsItem()
    {
        fixture.RequireAvailable();
        var merchant = Guid.CreateVersion7();
        var variant = Guid.CreateVersion7();
        var product = fixture.Stubs.Catalog.Publish(merchant, (variant, 3m));
        var customer = OrderApiFixture.NewCustomer();
        var line = new StubCartLine(product, variant, 1, 3m, Availability: "unavailable");
        var (_, version) = fixture.Stubs.Cart.Put(customer, merchant, "EUR", line);

        using var response = await fixture.CheckoutAsync(customer, version);

        var problem = await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.Conflict, "cart-has-unavailable-items");
        Assert.Equal([line.ItemId], problem.GetProperty("itemIds").EnumerateArray().Select(id => id.GetGuid()));
    }

    public static TheoryData<int> CartFailures() => [500, 503, 403, 404];

    [Theory]
    [MemberData(nameof(CartFailures))]
    public async Task NoUsableCartAnswer_Is503CartUnavailable_AndTheKeyStaysUsable(int status)
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var key = Guid.NewGuid().ToString("D");
        fixture.Stubs.Cart.FailNextSnapshot(StubFailure.Answer((HttpStatusCode)status));

        using (var response = await shop.CheckoutAsync(key))
        {
            await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "cart-unavailable");
            Assert.Equal("5", response.Headers.RetryAfter?.ToString());
        }

        await shop.CheckoutAsync(HttpStatusCode.Created, key);
    }

    [Fact]
    public async Task ARejectedServiceToken_IsRenewedOnce_BeforeTheCallFails()
    {
        // A 401 means the cached svc-order token may have been revoked: it is dropped and renewed, and the call repeated once.
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var tokens = fixture.Stubs.TokenRequests;
        fixture.Stubs.Cart.FailNextSnapshot(StubFailure.Answer(HttpStatusCode.Unauthorized));

        await shop.CheckoutAsync(HttpStatusCode.Created);

        Assert.True(fixture.Stubs.TokenRequests > tokens, "The token was renewed.");
    }

    [Fact]
    public async Task ACartTimeout_Is503CartUnavailable()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        fixture.Stubs.Cart.FailNextSnapshot(StubFailure.Timeout);

        using var response = await shop.CheckoutAsync();

        await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "cart-unavailable");
        Assert.Equal(0, await OrdersOfAsync(shop.Customer));
    }

    [Fact]
    public async Task AChangedCatalogPrice_Is409WithBothPrices_ReservesNothing_AndARefreshedCartChecksOut()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture, [19.99m]);
        var line = shop.Lines[0];
        fixture.Stubs.Catalog.SetPrice(line.ProductId, line.VariantId, 21.49m);
        var key = Guid.NewGuid().ToString("D");
        var creates = fixture.Stubs.Inventory.Creates;

        using (var response = await shop.CheckoutAsync(key))
        {
            var change = Assert.Single((await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.Conflict, "price-changed")).GetProperty("changes").EnumerateArray());
            Assert.Equal((19.99m, 21.49m, "EUR"), (
                change.GetProperty("previousUnitPrice").GetProperty("amount").GetDecimal(),
                change.GetProperty("unitPrice").GetProperty("amount").GetDecimal(),
                change.GetProperty("unitPrice").GetProperty("currency").GetString()));
        }

        Assert.Equal((0, creates), (await OrdersOfAsync(shop.Customer), fixture.Stubs.Inventory.Creates));

        // The customer acknowledges by refreshing the cart (a new version with the new price), with the same key.
        var (_, refreshed) = fixture.Stubs.Cart.Put(shop.Customer, shop.Merchant, "EUR", new StubCartLine(line.ProductId, line.VariantId, 2, 21.49m));
        using var accepted = await fixture.CheckoutAsync(shop.Customer, refreshed, key);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        Assert.Equal(42.98m, (await OrderApiFixture.ReadAsync(accepted)).GetProperty("total").GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task AChangedCurrency_IsAPriceChange()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture, [10m]);
        fixture.Stubs.Catalog.SetPrice(shop.Lines[0].ProductId, shop.Lines[0].VariantId, 10m, "USD");

        using var response = await shop.CheckoutAsync();

        var change = Assert.Single((await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.Conflict, "price-changed")).GetProperty("changes").EnumerateArray());
        Assert.Equal(("EUR", "USD"), (change.GetProperty("previousUnitPrice").GetProperty("currency").GetString(), change.GetProperty("unitPrice").GetProperty("currency").GetString()));
    }

    public static TheoryData<string> UnsellableLines() => ["unpublished", "inactive variant", "other merchant", "unstorable price"];

    [Theory]
    [MemberData(nameof(UnsellableLines))]
    public async Task ALineCatalogNoLongerSells_Is422ItemsUnavailable(string kind)
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture, [7m, 8m]);
        var line = shop.Lines[1];
        switch (kind)
        {
            case "unpublished":
                fixture.Stubs.Catalog.Unpublish(line.ProductId);
                break;
            case "inactive variant":
                fixture.Stubs.Catalog.Deactivate(line.ProductId, line.VariantId);
                break;
            case "other merchant":
                var moved = fixture.Stubs.Catalog.Publish(Guid.CreateVersion7(), (line.VariantId, line.Price));
                fixture.Stubs.Cart.Put(shop.Customer, shop.Merchant, "EUR", new StubCartLine(shop.Lines[0].ProductId, shop.Lines[0].VariantId, 2, 7m), new StubCartLine(moved, line.VariantId, 2, line.Price));
                break;
            case "unstorable price":
                fixture.Stubs.Catalog.SetPrice(line.ProductId, line.VariantId, 8.005m);
                break;
        }

        using var response = await fixture.CheckoutAsync(shop.Customer, fixture.Stubs.Cart.VersionOf(shop.Customer));

        var problem = await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "items-unavailable");
        Assert.Single(problem.GetProperty("itemIds").EnumerateArray());
        Assert.Equal(0, await OrdersOfAsync(shop.Customer));
    }

    public static TheoryData<string> CatalogFailures() => ["500", "timeout", "malformed", "unknown 404"];

    [Theory]
    [MemberData(nameof(CatalogFailures))]
    public async Task NoUsableCatalogAnswer_Is503CatalogUnavailable_AndStoresNothing(string kind)
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        switch (kind)
        {
            case "500":
                fixture.Stubs.Catalog.FailNext(StubFailure.Answer(HttpStatusCode.InternalServerError));
                break;
            case "timeout":
                fixture.Stubs.Catalog.FailNext(StubFailure.Timeout);
                break;
            case "unknown 404":
                fixture.Stubs.Catalog.FailNext(StubFailure.Answer(HttpStatusCode.NotFound));
                break;
        }

        fixture.Stubs.Catalog.RawAnswer = kind == "malformed" ? "{\"id\":\"not-a-guid\"}" : null;
        try
        {
            using var response = await shop.CheckoutAsync();
            await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "catalog-unavailable");
        }
        finally
        {
            fixture.Stubs.Catalog.RawAnswer = null;
        }

        Assert.Equal(0, await OrdersOfAsync(shop.Customer));
    }

    [Fact]
    public async Task InsufficientStock_CreatesACheckoutFailedOrder_HoldingNoStock_AndReleasingItsCartClaim()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture, quantity: 3, stock: 2);

        var order = await shop.CheckoutAsync(HttpStatusCode.Created);

        Assert.Equal(("CheckoutFailed", "InsufficientStock"), (order.GetProperty("status").GetString(), order.GetProperty("failureReason").GetString()));
        Assert.Equal(2, shop.Available());
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM OutboxMessages WHERE JSON_VALUE(Envelope, '$.aggregateId') = '{order.GetProperty("id").GetGuid():D}'"));
        Assert.Equal("Completed", await fixture.Database.ScalarAsync<string>($"SELECT State FROM CheckoutSagas WHERE OrderId = '{order.GetProperty("id").GetGuid()}'"));
    }

    [Fact]
    public async Task AVariantInventoryDoesNotTrack_IsACheckoutFailedOrder()
    {
        fixture.RequireAvailable();
        var merchant = Guid.CreateVersion7();
        var variant = Guid.CreateVersion7();
        var product = fixture.Stubs.Catalog.Publish(merchant, (variant, 3m));
        var customer = OrderApiFixture.NewCustomer();
        var (_, version) = fixture.Stubs.Cart.Put(customer, merchant, "EUR", new StubCartLine(product, variant, 1, 3m));

        using var response = await fixture.CheckoutAsync(customer, version);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("ItemNotStocked", (await OrderApiFixture.ReadAsync(response)).GetProperty("failureReason").GetString());
    }

    [Fact]
    public async Task TheCorrelationId_ReachesCartCatalogAndInventory_AndIsCarriedByTheEvent()
    {
        fixture.RequireAvailable();
        var shop = Shop.Open(fixture);
        var correlation = $"corr-{Guid.NewGuid():N}";

        using var response = await fixture.CheckoutAsync(shop.Customer, shop.CartVersion, headers: new Dictionary<string, string> { ["X-Correlation-ID"] = correlation });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(correlation, Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
        var seen = fixture.Stubs.Requests.Where(request => request.CorrelationId == correlation).Select(request => request.Host).Distinct().Order().ToList();
        Assert.Equal(["cart.test", "catalog.test", "inventory.test"], seen);
        Assert.All(fixture.Stubs.Requests.Where(request => request.CorrelationId == correlation && request.Host != "catalog.test"), request => Assert.True(request.Authenticated));
        Assert.False(fixture.Stubs.Requests.Where(request => request.CorrelationId == correlation && request.Host == "catalog.test").Any(request => request.Authenticated), "Catalog's public read is anonymous.");
        var orderId = (await OrderApiFixture.ReadAsync(response)).GetProperty("id").GetGuid();
        var envelope = await fixture.Database.ScalarAsync<string>($"SELECT Envelope FROM OutboxMessages WHERE JSON_VALUE(Envelope, '$.aggregateId') = '{orderId:D}'");
        using var document = JsonDocument.Parse(envelope);
        Assert.Equal((correlation, correlation), (document.RootElement.GetProperty("correlationId").GetString(), document.RootElement.GetProperty("causationId").GetString()));
    }

    public static TheoryData<string, string> InvalidRequests() => new()
    {
        { "no key", "{\"cartVersion\":1}" },
        { "malformed key", "{\"cartVersion\":1}" },
        { "no version", "{}" },
        { "zero version", "{\"cartVersion\":0}" },
    };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task AnInvalidRequest_Is400ValidationFailed(string kind, string json)
    {
        var headers = kind switch
        {
            "no key" => new Dictionary<string, string>(),
            "malformed key" => new Dictionary<string, string> { ["Idempotency-Key"] = "not a valid key!" },
            _ => new Dictionary<string, string> { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") },
        };

        using var response = await fixture.SendAsync(OrderApiFixture.NewCustomer(), HttpMethod.Post, "/api/v1/orders", new StringContent(json, System.Text.Encoding.UTF8, "application/json"), headers);

        await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
    }

    [Theory]
    [InlineData("{\"cartVersion\":1,\"total\":0.01}")]
    [InlineData("{\"cartVersion\":1,\"customerSubject\":\"someone-else\"}")]
    [InlineData("{\"cartVersion\":1,\"lines\":[]}")]
    public async Task ABodyNamingAPriceOwnerOrLines_IsRefused(string json)
    {
        using var response = await fixture.SendAsync(
            OrderApiFixture.NewCustomer(), HttpMethod.Post, "/api/v1/orders", new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            new Dictionary<string, string> { ["Idempotency-Key"] = Guid.NewGuid().ToString("D") });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private Task<int> OrdersOfAsync(string customer) =>
        fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM Orders WHERE CustomerSubject = '{customer}'");
}

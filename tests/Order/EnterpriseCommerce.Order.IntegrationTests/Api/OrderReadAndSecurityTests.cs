using System.Net;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace EnterpriseCommerce.Order.IntegrationTests.Api;

/// <summary>
/// The customer's reads and the authorization of every endpoint (ORDER_API_CONTRACT.md sections 2, 4 and 5): storefront
/// customers only, and an order is only ever its owner's.
/// </summary>
public sealed class OrderReadAndSecurityTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    public static TheoryData<string> Endpoints() =>
    [
        $"POST /api/v1/orders",
        $"GET /api/v1/orders",
        $"GET /api/v1/orders/{Guid.CreateVersion7()}",
        $"POST /api/v1/orders/{Guid.CreateVersion7()}/cancel",
    ];

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task EveryEndpoint_NeedsAToken(string endpoint)
    {
        var (method, path) = Split(endpoint);

        using var response = await fixture.SendWithTokenAsync(null, method, path, method == HttpMethod.Post ? new { cartVersion = 1 } : null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    public static TheoryData<string> RejectedTokens() =>
        ["merchant-portal audience", "admin audience", "payment service token", "expired", "wrong typ", "unknown key", "other issuer", "garbage"];

    [Theory]
    [MemberData(nameof(RejectedTokens))]
    public async Task ATokenThatIsNotAValidStorefrontToken_Is401(string kind)
    {
        var token = kind switch
        {
            "merchant-portal audience" => fixture.Tokens.CreateToken(TokenSpec.Customer("someone") with { Audiences = [TestTokenIssuer.MerchantAudience], ClientId = "bff-merchant" }),
            "admin audience" => fixture.Tokens.CreateToken(TokenSpec.Customer("someone") with { Audiences = ["ec-admin"], ClientId = "bff-admin" }),
            "payment service token" => fixture.Tokens.CreateToken(new TokenSpec { Subject = "svc-order", ClientId = "svc-order", PrincipalType = "service", Audiences = ["payment-api"], Scope = "svc.order" }),
            "expired" => fixture.Tokens.CreateToken(TokenSpec.Customer("someone") with { ExpiresIn = TimeSpan.FromMinutes(-5) }),
            "wrong typ" => fixture.Tokens.CreateToken(TokenSpec.Customer("someone") with { TokenType = "JWT" }),
            "unknown key" => fixture.Tokens.CreateToken(TokenSpec.Customer("someone") with { SignWithUnknownKey = true }),
            "other issuer" => fixture.Tokens.CreateToken(TokenSpec.Customer("someone") with { Issuer = "https://evil.example/" }),
            "garbage" => "not-a-token",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        using var response = await fixture.SendWithTokenAsync(token, HttpMethod.Get, "/api/v1/orders");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    public static TheoryData<string> NotCustomers() => ["service principal", "svc client", "no principal type", "order service token"];

    [Theory]
    [MemberData(nameof(NotCustomers))]
    public async Task AStorefrontAudienceToken_ThatIsNotAUserToken_Is403(string kind)
    {
        var spec = kind switch
        {
            "service principal" => TokenSpec.Customer("svc-anything") with { PrincipalType = "service", ClientId = "svc-anything" },
            "svc client" => TokenSpec.Customer("someone") with { ClientId = "svc-anything" },
            "no principal type" => TokenSpec.Customer("someone") with { PrincipalType = null },
            // The service audience is accepted by the scheme (the internal endpoint), but never by a customer route.
            "order service token" => new TokenSpec { Subject = "svc-fulfillment", ClientId = "svc-fulfillment", PrincipalType = "service", Audiences = ["order-api"], Scope = "svc.order.fulfillment-snapshots" },
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        using var response = await fixture.SendWithTokenAsync(fixture.Tokens.CreateToken(spec), HttpMethod.Get, "/api/v1/orders");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ACustomer_ReadsAndCancelsOnlyTheirOwnOrders_AndForgedClaimsAreIgnored()
    {
        fixture.RequireAvailable();
        var alice = Shop.Open(fixture);
        var order = await alice.CheckoutAsync(HttpStatusCode.Created);
        var orderId = order.GetProperty("id").GetGuid();
        var bob = OrderApiFixture.NewCustomer();
        var forged = fixture.Tokens.CreateToken(TokenSpec.Customer(bob) with
        {
            ExtraClaims = new Dictionary<string, object> { ["tenant_id"] = alice.Merchant.ToString(), ["role"] = "MerchantOwner", ["customer_subject"] = alice.Customer },
        });

        using (var read = await fixture.SendWithTokenAsync(forged, HttpMethod.Get, $"/api/v1/orders/{orderId}"))
        {
            await OrderApiFixture.AssertProblemAsync(read, HttpStatusCode.NotFound, "order-not-found");
        }

        using (var cancel = await fixture.SendWithTokenAsync(forged, HttpMethod.Post, $"/api/v1/orders/{orderId}/cancel"))
        {
            await OrderApiFixture.AssertProblemAsync(cancel, HttpStatusCode.NotFound, "order-not-found");
        }

        using (var list = await fixture.SendWithTokenAsync(forged, HttpMethod.Get, "/api/v1/orders"))
        {
            Assert.Equal(0, (await OrderApiFixture.ReadAsync(list)).GetProperty("totalCount").GetInt64());
        }

        Assert.Equal("AwaitingPayment", (await fixture.GetOrderAsync(alice.Customer, orderId)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task AnUnknownOrder_Is404()
    {
        using var response = await fixture.SendAsync(OrderApiFixture.NewCustomer(), HttpMethod.Get, $"/api/v1/orders/{Guid.CreateVersion7()}");

        await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.NotFound, "order-not-found");
    }

    [Fact]
    public async Task TheList_IsTheCallersOrdersNewestFirst_Paged()
    {
        fixture.RequireAvailable();
        var customer = OrderApiFixture.NewCustomer();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add((await Shop.Open(fixture, customer: customer).CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid());
        }

        using var response = await fixture.SendAsync(customer, HttpMethod.Get, "/api/v1/orders?page=1&pageSize=2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await OrderApiFixture.ReadAsync(response);
        Assert.Equal((3L, 1, 2), (page.GetProperty("totalCount").GetInt64(), page.GetProperty("page").GetInt32(), page.GetProperty("pageSize").GetInt32()));
        Assert.Equal([ids[2], ids[1]], page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
        var first = page.GetProperty("items")[0];
        Assert.Equal(("AwaitingPayment", 39.98m, "EUR"), (first.GetProperty("status").GetString(), first.GetProperty("total").GetProperty("amount").GetDecimal(), first.GetProperty("total").GetProperty("currency").GetString()));
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=101")]
    [InlineData("pageSize=0")]
    public async Task AnInvalidPage_Is400(string query)
    {
        using var response = await fixture.SendAsync(OrderApiFixture.NewCustomer(), HttpMethod.Get, $"/api/v1/orders?{query}");

        await OrderApiFixture.AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task ADatabaseOutage_Is503WithRetryAfter_WithoutDetails()
    {
        await using var factory = fixture.CreateFactory(builder => builder.UseSetting("ConnectionStrings:OrderDatabase", OrderApiFixture.UnreachableDatabase));
        using var client = OrderApiFixture.CreateClient(factory, fixture.CustomerToken(OrderApiFixture.NewCustomer()));

        using var response = await client.GetAsync("/api/v1/orders", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("5", response.Headers.RetryAfter?.ToString());
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        foreach (var detail in new[] { "SqlException", "127.0.0.1", "Exception", "stack", "Server=" })
        {
            Assert.DoesNotContain(detail, body, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static (HttpMethod Method, string Path) Split(string endpoint)
    {
        var parts = endpoint.Split(' ');
        return (new HttpMethod(parts[0]), parts[1]);
    }
}

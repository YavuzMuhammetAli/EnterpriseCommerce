using System.Net;
using System.Text.Json;
using EnterpriseCommerce.Cart.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Cart.IntegrationTests.Api;

/// <summary>
/// The internal checkout hand-off for Order (ADR-032, CART_API_CONTRACT.md section 11): a version-checked snapshot and a
/// version-conditional completion, for an allow-listed service client only. These are the shapes Order's client relies
/// on, so this class is also Order's consumer contract test.
/// </summary>
public sealed class CheckoutHandOffTests(CartApiFixture fixture) : IClassFixture<CartApiFixture>
{
    private const string SnapshotPath = "/internal/v1/cart/checkout-snapshots";
    private const string CompletionPath = "/internal/v1/cart/checkout-completions";

    [Fact]
    public async Task TheSnapshot_AtTheReviewedVersion_IsTheCartAsTheCustomerReadsIt()
    {
        fixture.RequireAvailable();
        var (customer, cart) = await CartWithTwoLinesAsync();
        var version = cart.GetProperty("version").GetInt32();

        using var response = await fixture.SendWithTokenAsync(fixture.ServiceToken(), HttpMethod.Post, SnapshotPath, new { customerSubject = customer, cartVersion = version });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"\"{version}\"", response.Headers.ETag?.Tag);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var snapshot = await CartApiFixture.ReadAsync(response);
        Assert.Equal(cart.GetProperty("id").GetGuid(), snapshot.GetProperty("id").GetGuid());
        Assert.Equal(cart.GetProperty("merchantTenantId").GetGuid(), snapshot.GetProperty("merchantTenantId").GetGuid());
        Assert.Equal("EUR", snapshot.GetProperty("currency").GetString());

        // The fields Order's client reads (ADR-032 section 2): pinned here.
        var item = snapshot.GetProperty("items")[0];
        foreach (var field in new[] { "id", "productId", "variantId", "name", "sku", "options", "image", "quantity", "unitPrice", "availability" })
        {
            Assert.True(item.TryGetProperty(field, out _), $"The snapshot item lacks '{field}'.");
        }

        Assert.Equal((19.99m, "EUR", "available"), (item.GetProperty("unitPrice").GetProperty("amount").GetDecimal(), item.GetProperty("unitPrice").GetProperty("currency").GetString(), item.GetProperty("availability").GetString()));
    }

    [Fact]
    public async Task AnotherVersion_Is409_WithTheCurrentVersion()
    {
        fixture.RequireAvailable();
        var (customer, cart) = await CartWithTwoLinesAsync();
        var version = cart.GetProperty("version").GetInt32();

        using var response = await fixture.SendWithTokenAsync(fixture.ServiceToken(), HttpMethod.Post, SnapshotPath, new { customerSubject = customer, cartVersion = version - 1 });

        var problem = await CartApiFixture.AssertProblemAsync(response, HttpStatusCode.Conflict, "cart-version-mismatch");
        Assert.Equal(version, problem.GetProperty("currentVersion").GetInt32());
    }

    [Fact]
    public async Task NoCart_OrAnEmptyCart_Is422CartEmpty()
    {
        fixture.RequireAvailable();
        var (customer, _) = await CartWithTwoLinesAsync();
        using (var clear = await fixture.SendAsync(customer, HttpMethod.Delete, "/api/v1/cart/items"))
        {
            Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        }

        foreach (var subject in new[] { customer, CartApiFixture.NewCustomer() })
        {
            using var response = await fixture.SendWithTokenAsync(fixture.ServiceToken(), HttpMethod.Post, SnapshotPath, new { customerSubject = subject, cartVersion = 3 });
            await CartApiFixture.AssertProblemAsync(response, HttpStatusCode.UnprocessableEntity, "cart-empty");
        }
    }

    [Fact]
    public async Task TheCompletion_ClearsTheCheckedOutVersion_AndARepeatChangesNothing()
    {
        fixture.RequireAvailable();
        var (customer, cart) = await CartWithTwoLinesAsync();
        var body = new { customerSubject = customer, cartId = cart.GetProperty("id").GetGuid(), cartVersion = cart.GetProperty("version").GetInt32() };

        Assert.Equal("cleared", await CompleteAsync(body));
        Assert.Equal(0, (await fixture.GetCartAsync(customer)).GetProperty("items").GetArrayLength());
        Assert.Equal("cartChanged", await CompleteAsync(body));
    }

    [Fact]
    public async Task TheCompletion_KeepsACartTheCustomerChangedAfterTheSnapshot()
    {
        fixture.RequireAvailable();
        var (customer, cart) = await CartWithTwoLinesAsync();
        var line = cart.GetProperty("items")[0].GetProperty("id").GetGuid();
        using (var change = await fixture.SendAsync(customer, HttpMethod.Put, $"/api/v1/cart/items/{line}", new { quantity = 5 }))
        {
            Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        }

        Assert.Equal("cartChanged", await CompleteAsync(new { customerSubject = customer, cartId = cart.GetProperty("id").GetGuid(), cartVersion = cart.GetProperty("version").GetInt32() }));
        Assert.Equal(2, (await fixture.GetCartAsync(customer)).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task TheCompletion_OfAnotherCartOrNoCart_ChangesNothing()
    {
        fixture.RequireAvailable();
        var (customer, cart) = await CartWithTwoLinesAsync();

        Assert.Equal("cartChanged", await CompleteAsync(new { customerSubject = customer, cartId = Guid.CreateVersion7(), cartVersion = cart.GetProperty("version").GetInt32() }));
        Assert.Equal(2, (await fixture.GetCartAsync(customer)).GetProperty("items").GetArrayLength());
        Assert.Equal("noCart", await CompleteAsync(new { customerSubject = CartApiFixture.NewCustomer(), cartId = Guid.CreateVersion7(), cartVersion = 1 }));
    }

    public static TheoryData<string> RefusedCallers() => ["customer token", "not allow-listed", "wrong scope", "no principal type"];

    [Theory]
    [MemberData(nameof(RefusedCallers))]
    public async Task OnlyTheAllowListedServiceClientWithTheScope_MayCall(string kind)
    {
        var token = kind switch
        {
            "customer token" => fixture.CustomerToken(CartApiFixture.NewCustomer()),
            "not allow-listed" => fixture.ServiceToken("svc-other"),
            "wrong scope" => fixture.ServiceToken(scope: "svc.cart.read"),
            "no principal type" => fixture.Tokens.CreateToken(new TokenSpec { Subject = CartApiFixture.CheckoutClient, ClientId = CartApiFixture.CheckoutClient, PrincipalType = null, Audiences = ["cart-api"], Scope = "svc.cart.checkout" }),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        foreach (var path in new[] { SnapshotPath, CompletionPath })
        {
            using var response = await fixture.SendWithTokenAsync(token, HttpMethod.Post, path, new { customerSubject = "someone", cartId = Guid.CreateVersion7(), cartVersion = 1 });
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [Fact]
    public async Task NoToken_OrAnotherServicesAudience_Is401()
    {
        foreach (var token in new[] { null, fixture.ServiceToken(audience: "inventory-api") })
        {
            using var response = await fixture.SendWithTokenAsync(token, HttpMethod.Post, SnapshotPath, new { customerSubject = "someone", cartVersion = 1 });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    public static TheoryData<string> InvalidBodies() =>
    [
        "{\"cartVersion\":1}",
        "{\"customerSubject\":\" padded\",\"cartVersion\":1}",
        "{\"customerSubject\":\"someone\",\"cartVersion\":0}",
    ];

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task AnInvalidSnapshotRequest_Is400(string json)
    {
        using var response = await fixture.SendWithTokenAsync(fixture.ServiceToken(), HttpMethod.Post, SnapshotPath, new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        await CartApiFixture.AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
    }

    [Fact]
    public async Task AnUnknownMember_IsRefused_SoNoOwnerCanBeSmuggledIn()
    {
        using var response = await fixture.SendWithTokenAsync(
            fixture.ServiceToken(), HttpMethod.Post, CompletionPath, new StringContent("{\"customerSubject\":\"a\",\"cartId\":\"" + Guid.CreateVersion7() + "\",\"cartVersion\":1,\"owner\":\"b\"}", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task<string> CompleteAsync(object body)
    {
        using var response = await fixture.SendWithTokenAsync(fixture.ServiceToken(), HttpMethod.Post, CompletionPath, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await CartApiFixture.ReadAsync(response)).GetProperty("outcome").GetString()!;
    }

    private async Task<(string Customer, JsonElement Cart)> CartWithTwoLinesAsync()
    {
        var customer = CartApiFixture.NewCustomer();
        var tenant = Guid.CreateVersion7();
        var first = StubVariant.New();
        var second = StubVariant.New();
        await fixture.AddAsync(customer, fixture.Catalog.Publish(tenant, first), first.Id, 2);
        var cart = await fixture.AddAsync(customer, fixture.Catalog.Publish(tenant, second), second.Id, 1);
        return (customer, cart);
    }
}

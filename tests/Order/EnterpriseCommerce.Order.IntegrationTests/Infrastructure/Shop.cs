using System.Net;
using System.Text.Json;

namespace EnterpriseCommerce.Order.IntegrationTests.Infrastructure;

/// <summary>A merchant with published, stocked products, and a customer's cart of them, in the stubs.</summary>
public sealed record Shop(OrderApiFixture Fixture, Guid Merchant, string Customer, Guid CartId, int CartVersion, IReadOnlyList<(Guid ProductId, Guid VariantId, decimal Price, int Quantity)> Lines)
{
    /// <summary>
    /// Publishes one product per price with stock, and puts a cart of them for a new customer: quantity 2 of each by
    /// default.
    /// </summary>
    public static Shop Open(OrderApiFixture fixture, decimal[]? prices = null, int quantity = 2, int stock = 100, string? customer = null)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        var merchant = Guid.CreateVersion7();
        var lines = new List<(Guid, Guid, decimal, int)>();
        foreach (var price in prices ?? [19.99m])
        {
            var variant = Guid.CreateVersion7();
            var product = fixture.Stubs.Catalog.Publish(merchant, (variant, price));
            fixture.Stubs.Inventory.Stock(merchant, variant, stock);
            lines.Add((product, variant, price, quantity));
        }

        customer ??= OrderApiFixture.NewCustomer();
        var (cartId, version) = fixture.Stubs.Cart.Put(customer, merchant, "EUR", [.. lines.Select(line => new StubCartLine(line.Item1, line.Item2, line.Item4, line.Item3))]);
        return new Shop(fixture, merchant, customer, cartId, version, lines);
    }

    public Task<HttpResponseMessage> CheckoutAsync(string? key = null) => Fixture.CheckoutAsync(Customer, CartVersion, key);

    /// <summary>Checks out and asserts the status; returns the order.</summary>
    public async Task<JsonElement> CheckoutAsync(HttpStatusCode expected, string? key = null)
    {
        using var response = await CheckoutAsync(key);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    public string ReservationKey(Guid orderId) => $"order-{orderId:D}";

    public int Available(int line = 0) => Fixture.Stubs.Inventory.Available(Merchant, Lines[line].VariantId);
}

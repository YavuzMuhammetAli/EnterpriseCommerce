using System.Text.Json;
using EnterpriseCommerce.Order.Domain.Orders;
using EnterpriseCommerce.Order.Infrastructure.ServiceClients;

namespace EnterpriseCommerce.Order.UnitTests.Infrastructure;

/// <summary>
/// The strict mapping of Cart's, Catalog's and Inventory's answers (ADR-031 sections 5 and 6): a documented shape maps,
/// anything else is refused whole, and an open-set value is never mapped to a known one.
/// </summary>
public sealed class ServiceClientMappingTests
{
    private static readonly Guid Id = Guid.Parse("019ab9b0-5d6e-7f80-9a1b-2c3d4e5f6a7b");
    private static readonly Guid Variant = Guid.Parse("019ab9a2-bbbb-7ccc-8ddd-1e2f3a4b5c6d");
    private static readonly Guid Item = Guid.Parse("019ab9a3-1111-7aaa-8bbb-0c1d2e3f4a5b");

    [Theory]
    [InlineData("Active", ReservationState.Active)]
    [InlineData("Committed", ReservationState.Committed)]
    [InlineData("Released", ReservationState.Released)]
    [InlineData("Expired", ReservationState.Expired)]
    public void AReservation_MapsItsStatusLinesExpiryAndVersion(string status, ReservationState expected)
    {
        var reservation = InventoryReservationClient.Reservation(Document(Reservation(status)))!;

        Assert.Equal((Id, expected, 1L), (reservation.ReservationId, reservation.Status, reservation.Version));
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 10, 15, 0, TimeSpan.Zero), reservation.ExpiresAt);
        Assert.Equal((Variant, Item, 2), (reservation.Lines[0].VariantId, reservation.Lines[0].InventoryItemId, reservation.Lines[0].Quantity));
    }

    [Theory]
    [InlineData("Paused")]
    [InlineData("active")]
    public void AnUnknownReservationStatus_IsNeverMappedToAKnownOne(string status)
    {
        Assert.Null(InventoryReservationClient.Reservation(Document(Reservation(status))));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"id\":\"not-a-guid\",\"status\":\"Active\",\"expiresAt\":\"2026-11-28T10:15:00+00:00\",\"version\":1,\"lines\":[]}")]
    [InlineData("{\"id\":\"019ab9b0-5d6e-7f80-9a1b-2c3d4e5f6a7b\",\"status\":\"Active\",\"expiresAt\":\"tomorrow\",\"version\":1,\"lines\":[]}")]
    [InlineData("{\"id\":\"019ab9b0-5d6e-7f80-9a1b-2c3d4e5f6a7b\",\"status\":\"Active\",\"expiresAt\":\"2026-11-28T10:15:00+00:00\",\"version\":1,\"lines\":[{\"variantId\":\"x\"}]}")]
    public void AMalformedReservation_IsRefusedWhole(string json)
    {
        Assert.Null(InventoryReservationClient.Reservation(JsonDocument.Parse(json)));
    }

    [Fact]
    public void ACartSnapshot_MapsItsLines_AndOnlyAvailableCountsAsAvailable()
    {
        var snapshot = CartCheckoutClient.Map(Document("""
            { "id": "019ab9b0-5d6e-7f80-9a1b-2c3d4e5f6a7b", "version": 4, "merchantTenantId": "019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b", "currency": "EUR",
              "items": [
                { "id": "019ab9a3-1111-7aaa-8bbb-0c1d2e3f4a5b", "productId": "019ab9a2-aaaa-7bbb-8ccc-0d1e2f3a4b5c", "variantId": "019ab9a2-bbbb-7ccc-8ddd-1e2f3a4b5c6d",
                  "quantity": 2, "unitPrice": { "amount": 19.99, "currency": "EUR" }, "availability": "available" },
                { "id": "019ab9a3-2222-7aaa-8bbb-0c1d2e3f4a5c", "productId": "019ab9a2-aaaa-7bbb-8ccc-0d1e2f3a4b5c", "variantId": "019ab9a2-cccc-7ddd-8eee-2f3a4b5c6d7e",
                  "quantity": 1, "unitPrice": { "amount": 5, "currency": "EUR" }, "availability": "backordered" }
              ] }
            """))!;

        Assert.Equal((Id, 4, "EUR"), (snapshot.CartId, snapshot.Version, snapshot.Currency));
        Assert.Equal([(2, 19.99m, true), (1, 5m, false)], snapshot.Lines.Select(line => (line.Quantity, line.UnitPrice, line.IsAvailable)));
    }

    [Theory]
    [InlineData("{\"id\":\"019ab9b0-5d6e-7f80-9a1b-2c3d4e5f6a7b\",\"version\":1,\"merchantTenantId\":null,\"currency\":null,\"items\":[]}")]
    [InlineData("{\"id\":\"019ab9b0-5d6e-7f80-9a1b-2c3d4e5f6a7b\",\"version\":\"4\",\"merchantTenantId\":\"019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b\",\"currency\":\"EUR\",\"items\":[]}")]
    public void ACartWithoutLines_OrAWrongKind_IsRefused(string json)
    {
        Assert.Null(CartCheckoutClient.Map(JsonDocument.Parse(json)));
    }

    [Fact]
    public void ACatalogProduct_KeepsActiveVariantsOnly_WithTheirRawPrice()
    {
        var product = CatalogProductReader.Map(Id, $$"""
            { "id": "{{Id}}", "tenantId": "019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b", "name": "Blue shirt",
              "variants": [
                { "id": "{{Variant}}", "sku": "BS-M", "options": [ { "key": "size", "value": "M" } ], "price": { "amount": 19.995, "currency": "EUR" }, "isActive": true },
                { "id": "019ab9a2-cccc-7ddd-8eee-2f3a4b5c6d7e", "sku": "BS-L", "options": [], "price": { "amount": 21, "currency": "EUR" }, "isActive": false }
              ],
              "media": [ { "url": "https://cdn.example.com/a.jpg", "altText": "Front" } ] }
            """)!;

        var variant = Assert.Single(product.ActiveVariants.Values);
        Assert.Equal((Variant, 19.995m, "https://cdn.example.com/a.jpg"), (variant.VariantId, variant.Price, product.ImageUrl));
        Assert.Null(ProductSnapshot.TryCreate(product.ProductId, variant.VariantId, variant.Sku, product.Name, variant.Options, product.ImageUrl, product.ImageAltText, variant.Price, variant.Currency));
    }

    [Fact]
    public void ACatalogAnswerForAnotherProduct_IsRefused()
    {
        Assert.Null(CatalogProductReader.Map(Guid.CreateVersion7(), $$"""{ "id": "{{Id}}", "tenantId": "019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b", "name": "x", "variants": [], "media": [] }"""));
    }

    private static string Reservation(string status) => $$"""
        { "id": "{{Id}}", "tenantId": "019ab9a1-2c3d-7e4f-8a5b-6c7d8e9f0a1b", "status": "{{status}}",
          "lines": [ { "inventoryItemId": "{{Item}}", "productId": "019ab9a2-aaaa-7bbb-8ccc-0d1e2f3a4b5c", "variantId": "{{Variant}}", "quantity": 2 } ],
          "reference": "order-x", "createdAt": "2026-11-28T10:00:00+00:00", "expiresAt": "2026-11-28T10:15:00+00:00", "completedAt": null, "version": 1 }
        """;

    private static JsonDocument Document(string json) => JsonDocument.Parse(json);
}

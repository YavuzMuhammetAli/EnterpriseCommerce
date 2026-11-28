using System.Net;
using System.Text.Json;
using EnterpriseCommerce.Catalog.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Catalog.IntegrationTests.Api;

/// <summary>
/// The parts of the public product read that Order depends on at checkout (CATALOG_API_CONTRACT.md section 2.2,
/// ADR-031 section 5). Order revalidates every line against this anonymous read: it snapshots the same fields as Cart,
/// fixes the price from the current answer, and treats only the <c>product-not-found</c> type as "no longer sold". A
/// change that breaks one of these assertions breaks checkout, and needs a contract change first.
/// </summary>
public sealed class OrderConsumerContractTests(CatalogMongoFixture fixture) : IClassFixture<CatalogMongoFixture>
{
    private const string ProductNotFoundType = "https://errors.enterprisecommerce.example/catalog/product-not-found";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task APublishedProduct_CarriesTheSellerTheActiveVariantsAndTheirExactPrices()
    {
        fixture.RequireAvailable();
        var (tenantId, productId, _, _, _) = await PublishAsync("order-contract", 19.99m);

        var product = await ReadPublicAsync(productId);

        Assert.Equal(productId.ToString("D"), product.GetProperty("id").GetString());
        Assert.Equal(tenantId.ToString("D"), product.GetProperty("tenantId").GetString());
        Assert.Equal("Order contract shirt", product.GetProperty("name").GetString());
        var variant = Assert.Single(product.GetProperty("variants").EnumerateArray());
        Assert.True(Guid.TryParseExact(variant.GetProperty("id").GetString(), "D", out _));
        Assert.Equal(("OC-M", JsonValueKind.True), (variant.GetProperty("sku").GetString(), variant.GetProperty("isActive").ValueKind));
        Assert.Equal("size", Assert.Single(variant.GetProperty("options").EnumerateArray()).GetProperty("key").GetString());
        var price = variant.GetProperty("price");
        Assert.Equal(JsonValueKind.Number, price.GetProperty("amount").ValueKind);
        Assert.Equal((19.99m, "EUR"), (price.GetProperty("amount").GetDecimal(), price.GetProperty("currency").GetString()));
    }

    [Fact]
    public async Task APriceChange_IsVisibleOnTheVeryNextRead()
    {
        // Order fixes the order's price from this read (ADR-031 section 5), so the read must never serve an older price.
        fixture.RequireAvailable();
        var (tenantId, productId, owner, version, categoryId) = await PublishAsync("order-contract-price", 19.99m);
        var variantId = (await ReadPublicAsync(productId)).GetProperty("variants")[0].GetProperty("id").GetGuid();

        using (var replace = await fixture.SendAsync(owner, HttpMethod.Put, $"/api/v1/catalog/tenants/{tenantId}/products/{productId}", Body("order-contract-price", 17.49m, categoryId, variantId), CatalogApi.IfMatch(version)))
        {
            Assert.True(replace.StatusCode == HttpStatusCode.OK, await replace.Content.ReadAsStringAsync(Token));
        }

        var variant = (await ReadPublicAsync(productId)).GetProperty("variants")[0];
        Assert.Equal((variantId, 17.49m), (variant.GetProperty("id").GetGuid(), variant.GetProperty("price").GetProperty("amount").GetDecimal()));
    }

    [Fact]
    public async Task AnArchivedProduct_AnswersTheExactProblemTypeOrderRecognizes()
    {
        fixture.RequireAvailable();
        var (tenantId, productId, owner, _, _) = await PublishAsync("order-contract-archived", 5m);

        using (var archive = await fixture.SendAsync(owner, HttpMethod.Post, $"/api/v1/catalog/tenants/{tenantId}/products/{productId}/archive"))
        {
            Assert.True(archive.StatusCode == HttpStatusCode.OK, await archive.Content.ReadAsStringAsync(Token));
        }

        using var response = await fixture.CreateClient().GetAsync($"/api/v1/catalog/products/{productId:D}", Token);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(ProductNotFoundType, (await CatalogApi.ReadAsync(response)).GetProperty("type").GetString());
    }

    private static object Body(string slug, decimal amount, Guid categoryId, Guid? variantId = null) => new
    {
        slug,
        name = "Order contract shirt",
        categoryIds = new[] { categoryId },
        variants = new object[]
        {
            variantId is { } id
                ? new { id, sku = "OC-M", options = new[] { new { key = "size", value = "M" } }, price = new { amount, currency = "EUR" }, isActive = true }
                : new { sku = "OC-M", options = new[] { new { key = "size", value = "M" } }, price = new { amount, currency = "EUR" }, isActive = true },
        },
    };

    private async Task<(Guid TenantId, Guid ProductId, string Owner, long Version, Guid CategoryId)> PublishAsync(string slug, decimal amount)
    {
        var tenantId = fixture.NewTenant(out var owner, out _);
        var category = await fixture.SeedCategoryAsync();
        var created = await fixture.CreateProductAsync(tenantId, owner, new
        {
            slug,
            name = "Order contract shirt",
            categoryIds = new[] { category.Id },
            variants = new object[]
            {
                new { sku = "OC-M", options = new[] { new { key = "size", value = "M" } }, price = new { amount, currency = "EUR" }, isActive = true },
            },
        });
        var productId = created.GetProperty("id").GetGuid();
        using var publish = await fixture.SendAsync(owner, HttpMethod.Post, $"/api/v1/catalog/tenants/{tenantId}/products/{productId}/publish");
        Assert.True(publish.StatusCode == HttpStatusCode.OK, await publish.Content.ReadAsStringAsync(Token));
        var published = await CatalogApi.ReadAsync(publish);
        return (tenantId, productId, owner, published.GetProperty("version").GetInt64(), category.Id);
    }

    private async Task<JsonElement> ReadPublicAsync(Guid productId)
    {
        // Anonymously, as Order calls it: no token at all.
        using var response = await fixture.CreateClient().GetAsync($"/api/v1/catalog/products/{productId:D}", Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await CatalogApi.ReadAsync(response);
    }
}

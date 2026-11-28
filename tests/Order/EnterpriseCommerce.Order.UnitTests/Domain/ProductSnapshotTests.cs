using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.UnitTests.Domain;

/// <summary>What an order line can store from Catalog (ADR-031 sections 4 and 5): exact prices, bounded text.</summary>
public sealed class ProductSnapshotTests
{
    [Theory]
    [InlineData(0.01)]
    [InlineData(19.99)]
    [InlineData(1000000000)]
    public void ACatalogPrice_IsAccepted(double price)
    {
        Assert.NotNull(Create(price: (decimal)price));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("19.999")]
    [InlineData("0.001")]
    [InlineData("1000000000.01")]
    public void AnAmountThatIsNotAnExactCatalogPrice_IsRefused_NeverRounded(string price)
    {
        Assert.Null(Create(price: decimal.Parse(price, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Theory]
    [InlineData("EUR")]
    [InlineData("USD")]
    [InlineData("GBP")]
    [InlineData("TRY")]
    public void TheSupportedCurrencies_AreAccepted(string currency)
    {
        Assert.NotNull(Create(currency: currency));
    }

    [Theory]
    [InlineData("JPY")]
    [InlineData("eur")]
    [InlineData("")]
    [InlineData(null)]
    public void AnotherCurrency_IsRefused(string? currency)
    {
        Assert.Null(Create(currency: currency));
    }

    [Fact]
    public void TextBeyondTheBounds_IsRefused()
    {
        Assert.Null(Create(name: new string('n', ProductSnapshot.MaxNameLength + 1)));
        Assert.Null(Create(sku: new string('s', ProductSnapshot.MaxSkuLength + 1)));
        Assert.Null(Create(name: "   "));
        Assert.Null(Create(options: [.. Enumerable.Range(0, ProductSnapshot.MaxOptions + 1).Select(i => new VariantOption($"k{i}", "v"))]));
        Assert.Null(Create(options: [new VariantOption("", "v")]));
    }

    [Fact]
    public void OnlyAnHttpsImage_IsKept_AndItsAltTextOnlyWithIt()
    {
        Assert.Null(Create(imageUrl: "http://cdn.example.com/a.jpg"));
        Assert.Null(Create(imageUrl: "not a url"));
        var withoutImage = Create(imageUrl: null, altText: "orphan")!;
        Assert.Null(withoutImage.ImageAltText);
    }

    private static ProductSnapshot? Create(
        decimal price = 19.99m,
        string? currency = "EUR",
        string? name = "Blue shirt",
        string? sku = "BS-M",
        IReadOnlyList<VariantOption>? options = null,
        string? imageUrl = "https://cdn.example.com/a.jpg",
        string? altText = "Front") =>
        ProductSnapshot.TryCreate(Guid.CreateVersion7(), Guid.CreateVersion7(), sku, name, options, imageUrl, altText, price, currency);
}

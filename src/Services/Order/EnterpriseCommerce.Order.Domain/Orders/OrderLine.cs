namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>
/// One line of an order: an immutable snapshot of Catalog's product at checkout, a whole quantity, and the line total
/// computed by Order (ADR-031 sections 4 and 5, ADR-013 rule 5). Nothing changes a line after the order is placed.
/// </summary>
public sealed class OrderLine
{
    private readonly List<VariantOption> _options = [];

    private OrderLine(Guid id, int lineNumber, ProductSnapshot snapshot, int quantity)
    {
        Id = id;
        LineNumber = lineNumber;
        ProductId = snapshot.ProductId;
        VariantId = snapshot.VariantId;
        Sku = snapshot.Sku;
        Name = snapshot.Name;
        _options = [.. snapshot.Options];
        ImageUrl = snapshot.ImageUrl;
        ImageAltText = snapshot.ImageAltText;
        Quantity = quantity;
        UnitPrice = snapshot.UnitPrice;
        LineTotal = snapshot.UnitPrice * quantity;
        Currency = snapshot.Currency;
    }

    /// <summary>For the persistence layer only.</summary>
    private OrderLine()
    {
        Sku = string.Empty;
        Name = string.Empty;
        Currency = string.Empty;
    }

    public Guid Id { get; private set; }

    /// <summary>The line's position in the order, from 1, in the cart's order.</summary>
    public int LineNumber { get; private set; }

    public Guid ProductId { get; private set; }

    public Guid VariantId { get; private set; }

    public string Sku { get; private set; }

    public string Name { get; private set; }

    public IReadOnlyList<VariantOption> Options => _options;

    public string? ImageUrl { get; private set; }

    public string? ImageAltText { get; private set; }

    public int Quantity { get; private set; }

    public decimal UnitPrice { get; private set; }

    /// <summary><c>UnitPrice × Quantity</c>, exact.</summary>
    public decimal LineTotal { get; private set; }

    public string Currency { get; private set; }

    internal static OrderLine Create(Guid id, int lineNumber, ProductSnapshot snapshot, int quantity)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new OrderLine(id, lineNumber, snapshot, quantity);
    }
}

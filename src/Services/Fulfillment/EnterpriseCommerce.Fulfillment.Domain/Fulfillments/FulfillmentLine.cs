namespace EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

/// <summary>One option of a variant, for example size M.</summary>
public sealed record LineOption(string Key, string Value);

/// <summary>
/// The text and quantity limits of a line. They mirror Order's own, so every confirmed order's line fits (ADR-037
/// section 2).
/// </summary>
public static class LineLimits
{
    public const int MaxLines = 50;
    public const int MaxQuantity = 99;
    public const int MaxSkuLength = 64;
    public const int MaxNameLength = 200;
    public const int MaxOptions = 10;
    public const int MaxOptionKeyLength = 40;
    public const int MaxOptionValueLength = 100;
}

/// <summary>A line as Order's snapshot states it, before it is validated and copied into a fulfillment.</summary>
public sealed record SnapshotLine(
    int LineNumber,
    Guid ProductId,
    Guid VariantId,
    string Sku,
    string Name,
    IReadOnlyList<LineOption> Options,
    int Quantity);

/// <summary>
/// One line of a fulfillment: an immutable copy of what to pack, taken once from Order's snapshot. It carries no price
/// (ADR-037 section 1). Nothing changes a line after the fulfillment is created, and a database trigger refuses it too.
/// </summary>
public sealed class FulfillmentLine
{
    private readonly List<LineOption> _options = [];

    internal FulfillmentLine(SnapshotLine line)
    {
        LineNumber = line.LineNumber;
        ProductId = line.ProductId;
        VariantId = line.VariantId;
        Sku = line.Sku;
        Name = line.Name;
        _options = [.. line.Options];
        Quantity = line.Quantity;
    }

    /// <summary>For the persistence layer only.</summary>
    private FulfillmentLine()
    {
        Sku = string.Empty;
        Name = string.Empty;
    }

    public int LineNumber { get; private set; }

    public Guid ProductId { get; private set; }

    public Guid VariantId { get; private set; }

    public string Sku { get; private set; }

    public string Name { get; private set; }

    public IReadOnlyList<LineOption> Options => _options;

    public int Quantity { get; private set; }

    /// <summary>Whether a snapshot line is within every limit.</summary>
    internal static bool IsValid(SnapshotLine line) =>
        line is not null
        && line.LineNumber >= 1
        && line.ProductId != Guid.Empty
        && line.VariantId != Guid.Empty
        && IsText(line.Sku, LineLimits.MaxSkuLength)
        && IsText(line.Name, LineLimits.MaxNameLength)
        && line.Quantity is >= 1 and <= LineLimits.MaxQuantity
        && line.Options is { Count: <= LineLimits.MaxOptions }
        && line.Options.All(option => option is not null
            && IsText(option.Key, LineLimits.MaxOptionKeyLength)
            && IsText(option.Value, LineLimits.MaxOptionValueLength));

    private static bool IsText(string? value, int maxLength) =>
        value is { Length: > 0 } && value.Length <= maxLength && !string.IsNullOrWhiteSpace(value);
}

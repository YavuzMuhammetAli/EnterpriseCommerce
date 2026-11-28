namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>
/// The money rules of an order (ADR-031 section 4). Amounts are <see cref="decimal"/>, never floating point, and every
/// amount has at most two decimals. A unit price comes from Catalog with at most two decimals and a quantity is a whole
/// number, so a line total (<c>unit price × quantity</c>) and a sum of line totals are exact: no rounding ever happens,
/// and an amount with more decimals is refused, never rounded.
/// </summary>
public static class OrderMoney
{
    /// <summary>The decimals of every amount: the minor unit of every supported currency.</summary>
    public const int Decimals = 2;

    /// <summary>The largest unit price: Catalog's bound (ADR-024 section 4).</summary>
    public const decimal MaxUnitPrice = 1_000_000_000m;

    /// <summary>The largest line total and order total: 50 lines of 99 units at the largest price, far within <c>decimal(19,2)</c>.</summary>
    public const decimal MaxTotal = MaxUnitPrice * CustomerOrder.MaxQuantity * CustomerOrder.MaxLines;

    /// <summary>
    /// The currencies an order may be priced in: Catalog's (ADR-024 section 4), each with two minor-unit decimals. A
    /// currency Catalog adds later is refused at checkout until Order supports it.
    /// </summary>
    public static IReadOnlySet<string> SupportedCurrencies { get; } = new HashSet<string>(StringComparer.Ordinal) { "EUR", "USD", "GBP", "TRY" };

    public static bool IsSupportedCurrency(string? currency) => currency is not null && SupportedCurrencies.Contains(currency);

    /// <summary>A Catalog price: greater than 0, at most 1,000,000,000, with at most two decimals.</summary>
    public static bool IsValidUnitPrice(decimal amount) => amount > 0m && amount <= MaxUnitPrice && HasAtMostTwoDecimals(amount);

    public static bool HasAtMostTwoDecimals(decimal amount) => decimal.Round(amount, Decimals) == amount;
}

/// <summary>An exact amount in an order's currency.</summary>
public sealed record Money(decimal Amount, string Currency);

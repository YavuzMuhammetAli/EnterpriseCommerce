using System.Text.RegularExpressions;

namespace EnterpriseCommerce.Payment.Domain.Payments;

/// <summary>
/// The money rules of a payment (ADR-034 section 1, ADR-031 section 4): exact <see cref="decimal"/> amounts with at most
/// two decimals in one of Order's currencies, bounded by Order's largest total. Nothing is ever rounded.
/// </summary>
public static class PaymentMoney
{
    public const int Decimals = 2;

    /// <summary>Order's largest total: 50 lines of 99 units at Catalog's largest price.</summary>
    public const decimal MaxAmount = 1_000_000_000m * 99 * 50;

    /// <summary>Order's currencies, each with two minor-unit decimals.</summary>
    public static IReadOnlySet<string> SupportedCurrencies { get; } = new HashSet<string>(StringComparer.Ordinal) { "EUR", "USD", "GBP", "TRY" };

    public static bool IsSupportedCurrency(string? currency) => currency is not null && SupportedCurrencies.Contains(currency);

    /// <summary>Greater than 0, at most <see cref="MaxAmount"/>, with at most two decimals.</summary>
    public static bool IsValidAmount(decimal amount) => amount > 0m && amount <= MaxAmount && decimal.Round(amount, Decimals) == amount;
}

/// <summary>The references a payment keeps of its order and payer (ADR-034 section 1).</summary>
public static partial class PaymentReferences
{
    public const int MaxSubjectLength = 200;
    public const int OrderNumberLength = 13;
    public const int MaxPaymentMethodLength = 64;
    public const int MaxIdempotencyKeyLength = 100;
    public const int MaxClientIdLength = 100;
    public const int MaxCorrelationIdLength = 64;

    /// <summary>The Identity subject Order stated: opaque, compared ordinally.</summary>
    public static bool IsValidSubject(string? subject) =>
        subject is { Length: > 0 and <= MaxSubjectLength } && !subject.Any(char.IsControl) && subject.Trim().Length == subject.Length;

    /// <summary>Order's number format: <c>EC-</c> and 10 digits.</summary>
    public static bool IsValidOrderNumber(string? orderNumber) => orderNumber is not null && OrderNumberPattern().IsMatch(orderNumber);

    /// <summary>A synthetic payment method token (ADR-034 section 4): never card data.</summary>
    public static bool IsValidPaymentMethod(string? method) => method is not null && PaymentMethodPattern().IsMatch(method);

    [GeneratedRegex("^EC-[0-9]{10}$", RegexOptions.CultureInvariant)]
    private static partial Regex OrderNumberPattern();

    [GeneratedRegex("^[a-z0-9-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex PaymentMethodPattern();
}

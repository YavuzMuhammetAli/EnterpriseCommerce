using System.Text.RegularExpressions;

namespace EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

/// <summary>
/// What Order's internal fulfillment snapshot states about a confirmed order (ADR-038 section 1), validated. It is the
/// only way a fulfillment is created. It carries no price.
/// </summary>
public sealed partial record OrderSnapshot
{
    public const int MaxCustomerSubjectLength = 200;

    private OrderSnapshot(
        Guid orderId,
        Guid tenantId,
        string orderNumber,
        string customerSubject,
        string currency,
        DateTimeOffset confirmedAt,
        IReadOnlyList<SnapshotLine> lines)
    {
        OrderId = orderId;
        TenantId = tenantId;
        OrderNumber = orderNumber;
        CustomerSubject = customerSubject;
        Currency = currency;
        ConfirmedAt = confirmedAt;
        Lines = lines;
    }

    public Guid OrderId { get; }

    public Guid TenantId { get; }

    public string OrderNumber { get; }

    public string CustomerSubject { get; }

    public string Currency { get; }

    public DateTimeOffset ConfirmedAt { get; }

    public IReadOnlyList<SnapshotLine> Lines { get; }

    /// <summary>
    /// Validates a snapshot. Returns <c>null</c> and a bounded problem code (never customer data) when a value breaks a
    /// limit: no lines, more than <see cref="LineLimits.MaxLines"/>, a line over a limit, repeated line numbers, an
    /// unsupported currency, a malformed order number or subject.
    /// </summary>
    public static OrderSnapshot? TryCreate(
        Guid orderId,
        Guid tenantId,
        string? orderNumber,
        string? customerSubject,
        string? currency,
        DateTimeOffset confirmedAt,
        IReadOnlyList<SnapshotLine>? lines,
        out string? problem)
    {
        problem = null;
        if (orderId == Guid.Empty || tenantId == Guid.Empty)
        {
            problem = "invalid_identity";
        }
        else if (orderNumber is null || !OrderNumberPattern().IsMatch(orderNumber))
        {
            problem = "invalid_order_number";
        }
        else if (customerSubject is not { Length: > 0 and <= MaxCustomerSubjectLength }
            || customerSubject.Any(char.IsControl)
            || customerSubject.Trim().Length != customerSubject.Length)
        {
            problem = "invalid_customer_subject";
        }
        else if (currency is null || !SupportedCurrencies.Contains(currency))
        {
            problem = "unsupported_currency";
        }
        else if (lines is null || lines.Count == 0)
        {
            problem = "no_lines";
        }
        else if (lines.Count > LineLimits.MaxLines)
        {
            problem = "too_many_lines";
        }
        else if (!lines.All(FulfillmentLine.IsValid))
        {
            problem = "invalid_line";
        }
        else if (lines.Select(line => line.LineNumber).Distinct().Count() != lines.Count)
        {
            problem = "duplicate_line_number";
        }

        return problem is null
            ? new OrderSnapshot(orderId, tenantId, orderNumber!, customerSubject!, currency!, confirmedAt, [.. lines!.OrderBy(line => line.LineNumber)])
            : null;
    }

    private static readonly HashSet<string> SupportedCurrencies = new(StringComparer.Ordinal) { "EUR", "USD", "GBP", "TRY" };

    [GeneratedRegex("^EC-[0-9]{10}$", RegexOptions.CultureInvariant)]
    private static partial Regex OrderNumberPattern();
}

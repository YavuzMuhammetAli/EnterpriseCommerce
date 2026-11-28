namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>
/// The owner of an order: the Identity subject (<c>sub</c>) of the storefront customer's token at checkout (ADR-031 section 9). It is
/// an opaque value, compared ordinally; Order never takes it from a request body or route, and it never changes.
/// </summary>
public static class CustomerSubject
{
    /// <summary>The longest subject the database stores (<c>Orders.CustomerSubject</c>).</summary>
    public const int MaxLength = 200;

    public static bool IsValid(string? subject) =>
        subject is { Length: > 0 and <= MaxLength } && !subject.Any(char.IsControl) && subject.Trim().Length == subject.Length;
}

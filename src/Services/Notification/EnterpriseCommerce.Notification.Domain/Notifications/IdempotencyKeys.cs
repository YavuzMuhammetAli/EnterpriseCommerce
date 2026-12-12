namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>
/// The three shapes of the notification idempotency key (ADR-040 section 7). A unique key deduplicates the notification; the
/// processed-event record deduplicates the fact.
/// </summary>
public static class IdempotencyKeys
{
    /// <summary>The longest key, also the column bound.</summary>
    public const int MaxLength = 200;

    /// <summary>A customer notification: <c>{template}:{orderId}</c>.</summary>
    public static string Customer(NotificationKind kind, Guid orderId)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (kind.IsSecurityEmail || kind == NotificationKind.MerchantOrderReceived)
        {
            throw new ArgumentException("The kind is not a customer notification.", nameof(kind));
        }

        return Bounded($"{kind.Key}:{RequireId(orderId)}");
    }

    /// <summary>The merchant fan-out parent: <c>merchant-order-received:{orderId}</c>.</summary>
    public static string MerchantParent(Guid orderId) => Bounded($"{NotificationKind.MerchantOrderReceived.Key}:{RequireId(orderId)}");

    /// <summary>One merchant child: <c>merchant-order-received:{orderId}:{subject}</c>.</summary>
    public static string MerchantChild(Guid orderId, string subject)
    {
        RequireToken(subject, nameof(subject));
        return Bounded($"{NotificationKind.MerchantOrderReceived.Key}:{RequireId(orderId)}:{subject}");
    }

    /// <summary>A security email: <c>security:{clientId}:{deliveryId}</c>.</summary>
    public static string Security(string clientId, Guid deliveryId)
    {
        RequireToken(clientId, nameof(clientId));
        return Bounded($"security:{clientId}:{RequireId(deliveryId)}");
    }

    private static string RequireId(Guid id) =>
        id == Guid.Empty ? throw new ArgumentException("The ID must not be empty.", nameof(id)) : id.ToString("D");

    private static void RequireToken(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains(':', StringComparison.Ordinal) || value.Any(char.IsControl))
        {
            throw new ArgumentException("The value must be a non-empty token without a colon.", name);
        }
    }

    private static string Bounded(string key) =>
        key.Length <= MaxLength ? key : throw new ArgumentException("The idempotency key is too long.", nameof(key));
}

namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>The maximum age of a notification (ADR-040 section 5): after it the notification is <c>Failed</c>, whatever its attempts.</summary>
public static class MaxAge
{
    /// <summary>The cap of order and merchant notifications, and the ceiling of every security email.</summary>
    public static readonly TimeSpan Default = TimeSpan.FromHours(24);

    /// <summary>
    /// When the notification stops being worth sending. Order and merchant notifications: 24 hours from creation. A security
    /// email: <c>min(expiresAtUtc, createdAt + the purpose's cap)</c>, never more than 24 hours.
    /// </summary>
    public static DateTimeOffset ExpiresAt(NotificationKind kind, DateTimeOffset createdAt, DateTimeOffset? tokenExpiresAt)
    {
        ArgumentNullException.ThrowIfNull(kind);

        if (!kind.IsSecurityEmail)
        {
            return createdAt + Default;
        }

        var cap = createdAt + (kind.SecurityMaxAge is { } purposeCap && purposeCap < Default ? purposeCap : Default);
        return tokenExpiresAt is { } expiry && expiry < cap ? expiry : cap;
    }
}

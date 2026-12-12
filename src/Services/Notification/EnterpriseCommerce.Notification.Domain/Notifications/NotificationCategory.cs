namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>
/// The preference categories (ADR-040 section 8). <c>Security</c> and <c>OrderUpdates</c> are mandatory and cannot be
/// switched off. <c>MerchantOrderActivity</c> is optional and on when no preference exists.
/// </summary>
public enum NotificationCategory
{
    Security = 0,

    OrderUpdates = 1,

    MerchantOrderActivity = 2,
}

/// <summary>Parsing and the mandatory rule of the categories.</summary>
public static class NotificationCategories
{
    /// <summary>Every category, in the order the API lists them.</summary>
    public static readonly IReadOnlyList<NotificationCategory> All =
        [NotificationCategory.Security, NotificationCategory.OrderUpdates, NotificationCategory.MerchantOrderActivity];

    /// <summary>Parses the API's category name. Exact and case-sensitive: anything else is unknown.</summary>
    public static bool TryParse(string? value, out NotificationCategory category)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.ToString(), value, StringComparison.Ordinal))
            {
                category = candidate;
                return true;
            }
        }

        category = default;
        return false;
    }
}

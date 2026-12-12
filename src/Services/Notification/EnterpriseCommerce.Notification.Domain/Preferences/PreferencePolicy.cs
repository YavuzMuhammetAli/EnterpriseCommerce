using EnterpriseCommerce.Notification.Domain.Notifications;

namespace EnterpriseCommerce.Notification.Domain.Preferences;

/// <summary>
/// Which categories a subject may switch off (ADR-040 section 8). <c>Security</c> and <c>OrderUpdates</c> are mandatory:
/// the customer can see that they cannot be disabled. <c>MerchantOrderActivity</c> is optional and on when no preference
/// row exists.
/// </summary>
public static class PreferencePolicy
{
    /// <summary>Mandatory categories cannot be disabled.</summary>
    public static bool IsMandatory(NotificationCategory category) => category != NotificationCategory.MerchantOrderActivity;

    /// <summary>The value when the subject never changed the category.</summary>
    public static bool DefaultEnabled(NotificationCategory category) => true;

    /// <summary>
    /// Whether a category is on for a subject. A mandatory category is always on, whatever is stored. For an optional one
    /// the stored value wins, and its absence means the default.
    /// </summary>
    public static bool IsEnabled(NotificationCategory category, bool? storedValue) =>
        IsMandatory(category) || (storedValue ?? DefaultEnabled(category));
}

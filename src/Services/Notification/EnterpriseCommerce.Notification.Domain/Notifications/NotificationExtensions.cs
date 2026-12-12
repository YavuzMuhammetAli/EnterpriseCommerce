namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>Helpers over the closed enums.</summary>
public static class NotificationEnumExtensions
{
    /// <summary>Terminal states are final: nothing leaves them (ADR-040 section 3).</summary>
    public static bool IsTerminal(this NotificationStatus status) =>
        status is NotificationStatus.Sent or NotificationStatus.Failed or NotificationStatus.Suppressed;

    /// <summary>The wire name of a security email purpose (the contract's value, not the member name).</summary>
    public static string ToWireName(this SecurityEmailPurpose purpose) => purpose switch
    {
        SecurityEmailPurpose.EmailConfirmation => "EmailConfirmation",
        SecurityEmailPurpose.Reset => "PasswordReset",
        _ => throw new ArgumentOutOfRangeException(nameof(purpose)),
    };

    /// <summary>Parses the contract's purpose value. Exact, case-sensitive; anything else is unknown.</summary>
    public static bool TryParsePurpose(string? value, out SecurityEmailPurpose purpose)
    {
        switch (value)
        {
            case "EmailConfirmation":
                purpose = SecurityEmailPurpose.EmailConfirmation;
                return true;
            case "PasswordReset":
                purpose = SecurityEmailPurpose.Reset;
                return true;
            default:
                purpose = default;
                return false;
        }
    }
}

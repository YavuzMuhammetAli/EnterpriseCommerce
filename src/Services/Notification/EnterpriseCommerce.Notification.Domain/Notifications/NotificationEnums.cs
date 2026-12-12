namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>The lifecycle state of a notification (ADR-040 section 3). An open set at the API: clients treat an unknown value as not final.</summary>
public enum NotificationStatus
{
    /// <summary>Staged and waiting for a worker.</summary>
    Pending = 0,

    /// <summary>A worker holds the lease and works on it.</summary>
    Processing = 1,

    /// <summary>A transient failure or an outage: the next attempt is due at <c>NextAttemptAt</c>.</summary>
    RetryScheduled = 2,

    /// <summary>The provider accepted the message. Never "delivered" (ADR-040 section 3).</summary>
    Sent = 3,

    /// <summary>A permanent rejection, exhausted retries, the maximum age passed, or the content was lost.</summary>
    Failed = 4,

    /// <summary>Deliberately not sent: a preference, an ineligible recipient, a stale fact or a policy rule.</summary>
    Suppressed = 5,

    /// <summary>A person must act: a configuration error, a second ambiguous outcome or a contract violation.</summary>
    RequiresIntervention = 6,
}

/// <summary>The delivery channel. Email is the only one (ADR-040 section 2).</summary>
public enum NotificationChannel
{
    Email = 0,
}

/// <summary>Who the recipient is in relation to the notification (ADR-040 section 2).</summary>
public enum RecipientRole
{
    /// <summary>The customer who placed the order.</summary>
    Customer = 0,

    /// <summary>An active Owner or Admin of the selling tenant.</summary>
    MerchantMember = 1,

    /// <summary>The holder of the account, for a security email (the address is given by Identity).</summary>
    AccountHolder = 2,
}

/// <summary>The outcome of one delivery attempt (ADR-040 section 4).</summary>
public enum AttemptOutcome
{
    /// <summary>Written before the send, so a crash leaves evidence.</summary>
    InFlight = 0,

    Accepted = 1,

    Transient = 2,

    Permanent = 3,

    ConfigurationError = 4,

    /// <summary>The message may or may not have been accepted (ADR-040 section 6).</summary>
    Ambiguous = 5,
}

/// <summary>The purpose of a security email (IDENTITY_API_CONTRACT.md section 4a). The wire values are <c>EmailConfirmation</c> and <c>PasswordReset</c>.</summary>
public enum SecurityEmailPurpose
{
    EmailConfirmation = 0,

    Reset = 1,
}

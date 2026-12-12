using EnterpriseCommerce.Notification.Domain.Notifications;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// The stored shape of a notification. The aggregate is not mapped directly: this row holds every column, including the ones
/// the aggregate derives (the category and the recipient role), so the database can constrain them.
/// </summary>
internal sealed class NotificationRow
{
    public Guid Id { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string Category { get; set; } = string.Empty;

    public string RecipientRole { get; set; } = string.Empty;

    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>The SHA-256 of a security email's canonical request (ADR-042 section 3). Never the address or the link.</summary>
    public string? RequestFingerprint { get; set; }

    public Guid? SourceEventId { get; set; }

    public string? CorrelationId { get; set; }

    public string? CausationId { get; set; }

    public Guid? TenantId { get; set; }

    public Guid? OrderId { get; set; }

    public string? RecipientSubject { get; set; }

    /// <summary>The template data as a JSON object (bounded, kind-validated, never an address or a link).</summary>
    public string TemplateData { get; set; } = "{}";

    public int TemplateVersion { get; set; }

    public string Culture { get; set; } = string.Empty;

    public NotificationStatus Status { get; set; }

    public int Attempts { get; set; }

    public int SendBudgetStart { get; set; }

    public int Deferrals { get; set; }

    public DateTimeOffset? NextAttemptAt { get; set; }

    public string? LeaseOwner { get; set; }

    public DateTimeOffset? LeaseUntil { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public string? LastErrorCode { get; set; }

    public string? ProviderMessageId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? SentAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public byte[]? RowVersion { get; set; }
}

internal sealed class DeliveryAttemptRow
{
    public Guid NotificationId { get; set; }

    public int Number { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public AttemptOutcome Outcome { get; set; }

    public string? ErrorCode { get; set; }

    public int? DurationMs { get; set; }

    public string? ProviderMessageId { get; set; }
}

/// <summary>The encrypted recipient and link of a security email (ADR-042 section 4). Transient: deleted at a terminal state or at <see cref="ExpiresAt" />.</summary>
internal sealed class ProtectedContentRow
{
    public const int MaxCiphertextBytes = 4096;

    public Guid NotificationId { get; set; }

    public byte[] Ciphertext { get; set; } = [];

    public DateTimeOffset ExpiresAt { get; set; }
}

internal sealed class PreferenceRow
{
    public string Subject { get; set; } = string.Empty;

    public string Category { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[]? RowVersion { get; set; }
}

/// <summary>One audited preference change. Append-only (a trigger refuses updates and deletes).</summary>
internal sealed class PreferenceChangeRow
{
    public long Id { get; set; }

    public string Subject { get; set; } = string.Empty;

    public string Category { get; set; } = string.Empty;

    public bool OldValue { get; set; }

    public bool NewValue { get; set; }

    public DateTimeOffset ChangedAt { get; set; }

    public string? CorrelationId { get; set; }
}

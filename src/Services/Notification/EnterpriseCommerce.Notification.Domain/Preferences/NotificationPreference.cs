using EnterpriseCommerce.Notification.Domain.Notifications;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Domain.Preferences;

/// <summary>One audited change of a preference (ADR-040 section 8). Append-only: no endpoint exposes it and none changes it.</summary>
public sealed record PreferenceChange(
    string Subject,
    NotificationCategory Category,
    bool OldValue,
    bool NewValue,
    DateTimeOffset ChangedAt,
    string? CorrelationId);

/// <summary>
/// A subject's explicit choice for one optional category. Only an explicit change writes a row, so a subject with no row
/// has the defaults of <see cref="PreferencePolicy" />.
/// </summary>
public sealed class NotificationPreference
{
    private NotificationPreference(string subject, NotificationCategory category, bool enabled, DateTimeOffset updatedAt)
    {
        Subject = subject;
        Category = category;
        Enabled = enabled;
        UpdatedAt = updatedAt;
    }

    public string Subject { get; }

    public NotificationCategory Category { get; }

    public bool Enabled { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Records a first explicit choice. Returns the audit record, or <see langword="null" /> when the value equals the default (nothing changed).</summary>
    public static NotificationPreference? Create(
        string subject,
        NotificationCategory category,
        bool enabled,
        DateTimeOffset now,
        string? correlationId,
        out PreferenceChange? change)
    {
        Validate(subject, category, correlationId);

        if (enabled == PreferencePolicy.DefaultEnabled(category))
        {
            change = null;
            return null;
        }

        change = new PreferenceChange(subject, category, PreferencePolicy.DefaultEnabled(category), enabled, now, correlationId);
        return new NotificationPreference(subject, category, enabled, now);
    }

    /// <summary>Restores a stored preference (used by persistence).</summary>
    public static NotificationPreference Restore(string subject, NotificationCategory category, bool enabled, DateTimeOffset updatedAt) =>
        new(subject, category, enabled, updatedAt);

    /// <summary>Changes the value. Returns the audit record, or <see langword="null" /> when the value already holds (a no-op: nothing is audited).</summary>
    public PreferenceChange? SetEnabled(bool enabled, DateTimeOffset now, string? correlationId)
    {
        Validate(Subject, Category, correlationId);

        if (enabled == Enabled)
        {
            return null;
        }

        var change = new PreferenceChange(Subject, Category, Enabled, enabled, now, correlationId);
        Enabled = enabled;
        UpdatedAt = now;
        return change;
    }

    private static void Validate(string subject, NotificationCategory category, string? correlationId)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > NotificationAggregate.MaxSubjectLength)
        {
            throw new ArgumentException("The subject must be 1 to 128 characters.", nameof(subject));
        }

        if (PreferencePolicy.IsMandatory(category))
        {
            throw new InvalidOperationException("A mandatory category has no preference.");
        }

        if (correlationId is { Length: > NotificationAggregate.MaxCorrelationLength })
        {
            throw new ArgumentException("The correlation ID is too long.", nameof(correlationId));
        }
    }
}

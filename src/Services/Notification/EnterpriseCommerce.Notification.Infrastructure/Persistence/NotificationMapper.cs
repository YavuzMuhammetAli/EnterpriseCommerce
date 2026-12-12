using System.Text.Json;
using System.Text.Encodings.Web;
using EnterpriseCommerce.Notification.Domain.Notifications;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// Maps between the aggregate and its rows. The aggregate is the source of truth for every column but the row version and
/// the request fingerprint (which only the security-email intake sets). Instants are stored in UTC.
/// </summary>
internal static class NotificationMapper
{
    // Relaxed escaping keeps the JSON short (a link or a carrier name has no markup in it); the value is data, never HTML.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static NotificationRow ToRow(NotificationAggregate notification)
    {
        var row = new NotificationRow { Id = notification.Id };
        Apply(row, notification);
        row.Kind = notification.Kind.Key;
        row.Category = notification.Category.ToString();
        row.RecipientRole = notification.RecipientRole.ToString();
        row.IdempotencyKey = notification.IdempotencyKey;
        row.SourceEventId = notification.SourceEventId;
        row.CorrelationId = notification.CorrelationId;
        row.CausationId = notification.CausationId;
        row.TenantId = notification.TenantId;
        row.OrderId = notification.OrderId;
        row.TemplateData = JsonSerializer.Serialize(notification.TemplateData.Values, Json);
        row.TemplateVersion = notification.TemplateVersion;
        row.Culture = notification.Culture;
        row.CreatedAt = Utc(notification.CreatedAt);
        row.ExpiresAt = Utc(notification.ExpiresAt);
        return row;
    }

    /// <summary>Copies the columns a notification's behaviour changes onto its stored row.</summary>
    public static void Apply(NotificationRow row, NotificationAggregate notification)
    {
        row.RecipientSubject = notification.RecipientSubject;
        row.Status = notification.Status;
        row.Attempts = notification.Attempts;
        row.SendBudgetStart = notification.SendBudgetStart;
        row.Deferrals = notification.Deferrals;
        row.NextAttemptAt = Utc(notification.NextAttemptAt);
        row.LeaseOwner = notification.LeaseOwner;
        row.LeaseUntil = Utc(notification.LeaseUntil);
        row.LastErrorCode = notification.LastErrorCode;
        row.ProviderMessageId = notification.ProviderMessageId;
        row.SentAt = Utc(notification.SentAt);
        row.CompletedAt = Utc(notification.CompletedAt);
    }

    public static DeliveryAttemptRow ToRow(Guid notificationId, DeliveryAttempt attempt)
    {
        var row = new DeliveryAttemptRow { NotificationId = notificationId, Number = attempt.Number };
        Apply(row, attempt);
        return row;
    }

    public static void Apply(DeliveryAttemptRow row, DeliveryAttempt attempt)
    {
        row.StartedAt = Utc(attempt.StartedAt);
        row.CompletedAt = Utc(attempt.CompletedAt);
        row.Outcome = attempt.Outcome;
        row.ErrorCode = attempt.ErrorCode;
        row.DurationMs = attempt.DurationMs;
        row.ProviderMessageId = attempt.ProviderMessageId;
    }

    /// <summary>The aggregate of a stored row. <paramref name="leaseOverride" /> restores another lease than the stored one (the claim store's recovery of an expired holder).</summary>
    public static NotificationAggregate ToAggregate(
        NotificationRow row,
        IEnumerable<DeliveryAttemptRow> attempts,
        (string? Owner, DateTimeOffset? Until)? leaseOverride = null) =>
        NotificationAggregate.Restore(new NotificationSnapshot
        {
            Id = row.Id,
            KindKey = row.Kind,
            IdempotencyKey = row.IdempotencyKey,
            SourceEventId = row.SourceEventId,
            CorrelationId = row.CorrelationId,
            CausationId = row.CausationId,
            TenantId = row.TenantId,
            OrderId = row.OrderId,
            RecipientSubject = row.RecipientSubject,
            TemplateData = JsonSerializer.Deserialize<Dictionary<string, string>>(row.TemplateData, Json) ?? [],
            TemplateVersion = row.TemplateVersion,
            Culture = row.Culture,
            Status = row.Status,
            AttemptCount = row.Attempts,
            SendBudgetStart = row.SendBudgetStart,
            Deferrals = row.Deferrals,
            NextAttemptAt = row.NextAttemptAt,
            LeaseOwner = leaseOverride is { } over ? over.Owner : row.LeaseOwner,
            LeaseUntil = leaseOverride is { } over2 ? over2.Until : row.LeaseUntil,
            ExpiresAt = row.ExpiresAt,
            LastErrorCode = row.LastErrorCode,
            ProviderMessageId = row.ProviderMessageId,
            CreatedAt = row.CreatedAt,
            SentAt = row.SentAt,
            CompletedAt = row.CompletedAt,
            DeliveryAttempts = attempts
                .Select(attempt => DeliveryAttempt.Restore(
                    attempt.Number, attempt.StartedAt, attempt.CompletedAt, attempt.Outcome, attempt.ErrorCode, attempt.DurationMs, attempt.ProviderMessageId))
                .ToList(),
        });

    private static DateTimeOffset Utc(DateTimeOffset value) => value.ToUniversalTime();

    private static DateTimeOffset? Utc(DateTimeOffset? value) => value?.ToUniversalTime();
}

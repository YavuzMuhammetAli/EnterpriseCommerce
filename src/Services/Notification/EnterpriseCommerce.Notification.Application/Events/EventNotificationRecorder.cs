using EnterpriseCommerce.Notification.Application.Delivery;

namespace EnterpriseCommerce.Notification.Application.Events;

/// <summary>What recording a fact did.</summary>
/// <param name="Kind">The stager's decision.</param>
/// <param name="Added">Rows inserted.</param>
/// <param name="Duplicates">Rows whose idempotency key existed: a no-op, the notification is already there.</param>
public sealed record RecordResult(StagingKind Kind, int Added, int Duplicates, string? Detail);

/// <summary>
/// The effect of a consumer (ADR-044 section 6): stage the rows of a fact. It runs inside the inbox's transaction, so it only
/// inserts: it calls no HTTP and no SMTP. A key conflict is a no-op, so a fact applied again after its processed-event record
/// was purged still creates no second email while the notification exists.
/// </summary>
public sealed class EventNotificationRecorder(NotificationStager stager, INotificationStagingStore store)
{
    public async Task<RecordResult> RecordAsync(NotificationFact fact, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var staged = stager.Stage(fact, now);
        var added = 0;
        var duplicates = 0;

        foreach (var notification in staged.Notifications)
        {
            if (await store.TryAddAsync(notification, cancellationToken))
            {
                added++;
            }
            else
            {
                duplicates++;
            }
        }

        return new RecordResult(staged.Kind, added, duplicates, staged.Detail);
    }
}

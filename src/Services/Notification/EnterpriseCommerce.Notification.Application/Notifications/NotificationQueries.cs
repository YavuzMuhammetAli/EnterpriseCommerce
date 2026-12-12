using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Application.Notifications;

/// <summary>
/// What the history shows (NOTIFICATION_API_CONTRACT.md section 3). Never an address, a provider ID, an error code or a body.
/// <c>Sent</c> means the provider accepted the message, not that it was delivered.
/// </summary>
public sealed record NotificationView(Guid Id, string Kind, string Status, string? Reference, DateTimeOffset CreatedAt, DateTimeOffset? SentAt);

public enum QueryStatus
{
    Ok,
    Invalid,
    NotFound,
}

public sealed record QueryResult<T>(QueryStatus Status, T? Value = default, IReadOnlyDictionary<string, string[]>? Errors = null)
{
    public static QueryResult<T> Ok(T value) => new(QueryStatus.Ok, value);

    public static QueryResult<T> NotFound { get; } = new(QueryStatus.NotFound);
}

/// <summary>The subject's own history. The subject comes from the token only; another subject's notification is not found.</summary>
public sealed class NotificationQueries(INotificationQueryStore store)
{
    public async Task<QueryResult<Page<NotificationView>>> ListAsync(string subject, int? page, int? pageSize, CancellationToken cancellationToken)
    {
        RequireSubject(subject);
        if (!PageRequest.TryCreate(page, pageSize, out var request, out var errors))
        {
            return new QueryResult<Page<NotificationView>>(QueryStatus.Invalid, Errors: errors);
        }

        var found = await store.ListAsync(subject, request, cancellationToken);

        // The store is scoped by subject; this keeps a store defect from becoming a disclosure.
        var items = found.Items.Where(notification => IsVisibleTo(notification, subject)).Select(ToView).ToList();
        return QueryResult<Page<NotificationView>>.Ok(new Page<NotificationView>(items, found.PageNumber, found.PageSize, found.TotalCount));
    }

    public async Task<QueryResult<NotificationView>> GetAsync(string subject, Guid notificationId, CancellationToken cancellationToken)
    {
        RequireSubject(subject);
        if (notificationId == Guid.Empty)
        {
            return QueryResult<NotificationView>.NotFound;
        }

        var notification = await store.FindAsync(subject, notificationId, cancellationToken);
        return notification is not null && IsVisibleTo(notification, subject)
            ? QueryResult<NotificationView>.Ok(ToView(notification))
            : QueryResult<NotificationView>.NotFound;
    }

    private static bool IsVisibleTo(NotificationAggregate notification, string subject) =>
        !notification.Kind.IsSecurityEmail && string.Equals(notification.RecipientSubject, subject, StringComparison.Ordinal);

    private static NotificationView ToView(NotificationAggregate notification) => new(
        notification.Id,
        notification.Kind.Key,
        notification.Status.ToString(),
        notification.Reference,
        notification.CreatedAt,
        notification.SentAt);

    private static void RequireSubject(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new ArgumentException("The subject must come from the token.", nameof(subject));
        }
    }
}

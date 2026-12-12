using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using Microsoft.EntityFrameworkCore;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// The customer's own history. Both reads filter by the subject in the query itself, on a binary-collated column, so another
/// subject's row is never read, whatever the case of the subject. Security emails have no subject and never appear.
/// </summary>
internal sealed class NotificationQueryStore(NotificationDbContext context) : INotificationQueryStore
{
    public Task<Page<NotificationAggregate>> ListAsync(string subject, PageRequest page, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentNullException.ThrowIfNull(page);

        return SqlServerFailures.RunAsync(
            nameof(ListAsync),
            async () =>
            {
                var own = context.Notifications.AsNoTracking().Where(n => n.RecipientSubject == subject);
                var total = await own.LongCountAsync(cancellationToken);
                var rows = await own
                    .OrderByDescending(n => n.CreatedAt)
                    .ThenByDescending(n => n.Id)
                    .Skip(page.Skip)
                    .Take(page.PageSize)
                    .ToListAsync(cancellationToken);
                return new Page<NotificationAggregate>(rows.Select(row => NotificationMapper.ToAggregate(row, [])).ToList(), page.Page, page.PageSize, total);
            },
            cancellationToken);
    }

    public Task<NotificationAggregate?> FindAsync(string subject, Guid notificationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        return SqlServerFailures.RunAsync(
            nameof(FindAsync),
            async () =>
            {
                var row = await context.Notifications.AsNoTracking()
                    .FirstOrDefaultAsync(n => n.Id == notificationId && n.RecipientSubject == subject, cancellationToken);
                return row is null ? null : NotificationMapper.ToAggregate(row, []);
            },
            cancellationToken);
    }
}

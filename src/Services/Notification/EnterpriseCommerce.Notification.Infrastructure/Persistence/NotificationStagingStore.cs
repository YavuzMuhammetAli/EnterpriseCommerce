using System.Data;
using EnterpriseCommerce.Notification.Application.Delivery;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// Stages the rows of a consumed fact (ADR-044 section 6). It works on the context it is given and <b>never opens a
/// transaction, saves or commits</b>: the inbox consumer's handler passes the inbox's own context, so the rows commit with the
/// fact's processed-event record or not at all. A key that already exists (in the database, or already staged on this context)
/// is a no-op that returns <see langword="false" />.
/// </summary>
/// <remarks>
/// M5's handler builds it as <c>new NotificationStagingStore(context)</c> with the <see cref="NotificationDbContext" /> the
/// inbox hands to it. When the inbox's transaction is open, the existence check takes a range lock on the key, held to
/// the commit, so two consumers of one fact cannot both stage a key. The unique index is the last line of defence: a
/// violation at commit fails the message, and its retry finds the row.
/// </remarks>
internal sealed class NotificationStagingStore(NotificationDbContext context) : INotificationStagingStore
{
    private const string KeyExistsSql = """
        SELECT 1 FROM [Notifications] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [IdempotencyKey] = @key
        """;

    public async Task<bool> TryAddAsync(NotificationAggregate notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);

        if (context.Notifications.Local.Any(row => string.Equals(row.IdempotencyKey, notification.IdempotencyKey, StringComparison.Ordinal)))
        {
            return false;
        }

        var exists = await SqlRunner.QueryAsync(
            context,
            KeyExistsSql,
            [new SqlParameter("@key", SqlDbType.VarChar, 200) { Value = notification.IdempotencyKey }],
            reader => reader.GetInt32(0),
            cancellationToken);
        if (exists.Count > 0)
        {
            return false;
        }

        context.Notifications.Add(NotificationMapper.ToRow(notification));
        return true;
    }
}

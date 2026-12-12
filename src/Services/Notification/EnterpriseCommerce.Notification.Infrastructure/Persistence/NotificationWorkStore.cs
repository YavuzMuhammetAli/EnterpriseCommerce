using System.Data;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// What the delivery processor reads and writes (ADR-040 section 4). No transaction is open while an HTTP or SMTP call runs:
/// every save is one short transaction that first re-locks the row and checks that the caller still holds its lease.
/// </summary>
internal sealed class NotificationWorkStore(NotificationDbContext context) : INotificationWorkStore
{
    private const string LockSql = """
        SELECT [Status], [LeaseOwner], [LeaseUntil], TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
        FROM [Notifications] WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
        WHERE [Id] = @id
        """;

    private const string KeyExistsSql = """
        SELECT 1 FROM [Notifications] WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE [IdempotencyKey] = @key
        """;

    public Task<NotificationAggregate?> LoadAsync(Guid notificationId, CancellationToken cancellationToken) =>
        SqlServerFailures.RunAsync(
            nameof(LoadAsync),
            async () =>
            {
                var row = await context.Notifications.AsNoTracking().FirstOrDefaultAsync(n => n.Id == notificationId, cancellationToken);
                if (row is null)
                {
                    return null;
                }

                var attempts = await context.DeliveryAttempts.AsNoTracking()
                    .Where(a => a.NotificationId == notificationId)
                    .OrderBy(a => a.Number)
                    .ToListAsync(cancellationToken);
                return NotificationMapper.ToAggregate(row, attempts);
            },
            cancellationToken);

    public Task<byte[]?> GetProtectedContentAsync(Guid notificationId, CancellationToken cancellationToken) =>
        SqlServerFailures.RunAsync(
            nameof(GetProtectedContentAsync),
            async () => await context.ProtectedContents.AsNoTracking()
                .Where(c => c.NotificationId == notificationId)
                .Select(c => c.Ciphertext)
                .FirstOrDefaultAsync(cancellationToken),
            cancellationToken);

    public Task<bool> SaveAsync(
        NotificationAggregate notification,
        string leaseOwner,
        IReadOnlyList<NotificationAggregate> newNotifications,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentException.ThrowIfNullOrEmpty(leaseOwner);
        ArgumentNullException.ThrowIfNull(newNotifications);

        return SqlServerFailures.RunAsync(
            nameof(SaveAsync),
            async () =>
            {
                context.ChangeTracker.Clear();
                try
                {
                    return await SaveOnceAsync(notification, leaseOwner, newNotifications, cancellationToken);
                }
                finally
                {
                    context.ChangeTracker.Clear();
                }
            },
            cancellationToken);
    }

    private async Task<bool> SaveOnceAsync(
        NotificationAggregate notification,
        string leaseOwner,
        IReadOnlyList<NotificationAggregate> newNotifications,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(SqlRunner.SetLockTimeout, cancellationToken);

        // Re-lock the row and look at it on the database's clock: the lease may have expired, and another worker may hold it now.
        var probe = (await SqlRunner.QueryAsync(
            context,
            LockSql,
            [new SqlParameter("@id", notification.Id)],
            reader => new LockProbe(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2), reader.GetFieldValue<DateTimeOffset>(3)),
            cancellationToken)).SingleOrDefault();

        if (probe is null
            || !string.Equals(probe.Status, nameof(NotificationStatus.Processing), StringComparison.Ordinal)
            || !string.Equals(probe.LeaseOwner, leaseOwner, StringComparison.Ordinal)
            || probe.LeaseUntil is not { } until
            || until <= probe.Now)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var row = await context.Notifications.SingleAsync(n => n.Id == notification.Id, cancellationToken);
        NotificationMapper.Apply(row, notification);

        var stored = await context.DeliveryAttempts.Where(a => a.NotificationId == notification.Id).ToListAsync(cancellationToken);
        foreach (var attempt in notification.DeliveryAttempts)
        {
            if (stored.FirstOrDefault(a => a.Number == attempt.Number) is { } existing)
            {
                NotificationMapper.Apply(existing, attempt);
            }
            else
            {
                context.DeliveryAttempts.Add(NotificationMapper.ToRow(notification.Id, attempt));
            }
        }

        foreach (var child in newNotifications)
        {
            // The range lock on the unique key serializes concurrent inserts of the same key; a key that exists is skipped.
            var exists = await SqlRunner.QueryAsync(context, KeyExistsSql, [new SqlParameter("@key", System.Data.SqlDbType.VarChar, 200) { Value = child.IdempotencyKey }], r => r.GetInt32(0), cancellationToken);
            if (exists.Count == 0)
            {
                context.Notifications.Add(NotificationMapper.ToRow(child));
            }
        }

        if (notification.IsTerminal)
        {
            // The recipient and link are deleted in the transaction of the terminal transition (ADR-042 section 4).
            await context.ProtectedContents.Where(c => c.NotificationId == notification.Id).ExecuteDeleteAsync(cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private sealed record LockProbe(string Status, string? LeaseOwner, DateTimeOffset? LeaseUntil, DateTimeOffset Now);
}

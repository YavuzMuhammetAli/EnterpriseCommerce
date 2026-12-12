using System.Data;
using EnterpriseCommerce.Notification.Application.Delivery;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// The security-email intake's writes (ADR-042 section 3). One transaction inserts the notification, its encrypted content and
/// the request fingerprint. Concurrent requests with one key are serialized by a range lock on the unique key: the second one
/// waits, then finds the first one's row and answers from it, so there is no window in which two rows or two answers exist.
/// </summary>
internal sealed class SecurityEmailStore(NotificationDbContext context) : ISecurityEmailStore
{
    private const string LockKeySql = """
        SELECT [Id], [Status], [RequestFingerprint]
        FROM [Notifications] WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
        WHERE [IdempotencyKey] = @key
        """;

    public Task<ExistingSecurityEmail?> FindAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        return SqlServerFailures.RunAsync(
            nameof(FindAsync),
            async () =>
            {
                var row = await context.Notifications.AsNoTracking()
                    .Where(n => n.IdempotencyKey == idempotencyKey)
                    .Select(n => new { n.Id, n.Status, n.RequestFingerprint })
                    .FirstOrDefaultAsync(cancellationToken);
                return row is null ? null : new ExistingSecurityEmail(row.Id, row.Status, row.RequestFingerprint ?? string.Empty);
            },
            cancellationToken);
    }

    public Task<SecurityEmailAddResult> AddAsync(
        NotificationAggregate notification,
        byte[] protectedContent,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(protectedContent);
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        if (protectedContent.Length is 0 or > ProtectedContentRow.MaxCiphertextBytes)
        {
            throw new ArgumentException("The protected content must be 1 to 4096 bytes.", nameof(protectedContent));
        }

        return SqlServerFailures.RunAsync(
            nameof(AddAsync),
            async () =>
            {
                context.ChangeTracker.Clear();
                try
                {
                    return await AddOnceAsync(notification, protectedContent, fingerprint, cancellationToken);
                }
                finally
                {
                    context.ChangeTracker.Clear();
                }
            },
            cancellationToken);
    }

    private async Task<SecurityEmailAddResult> AddOnceAsync(NotificationAggregate notification, byte[] protectedContent, string fingerprint, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(SqlRunner.SetLockTimeout, cancellationToken);

        var existing = (await SqlRunner.QueryAsync(
            context,
            LockKeySql,
            [new SqlParameter("@key", SqlDbType.VarChar, 200) { Value = notification.IdempotencyKey }],
            reader => new ExistingSecurityEmail(
                reader.GetGuid(0),
                Enum.Parse<EnterpriseCommerce.Notification.Domain.Notifications.NotificationStatus>(reader.GetString(1)),
                reader.IsDBNull(2) ? string.Empty : reader.GetString(2)),
            cancellationToken)).SingleOrDefault();

        if (existing is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return SecurityEmailAddResult.AlreadyThere(existing);
        }

        var row = NotificationMapper.ToRow(notification);
        row.RequestFingerprint = fingerprint;
        context.Notifications.Add(row);
        context.ProtectedContents.Add(new ProtectedContentRow
        {
            NotificationId = notification.Id,
            Ciphertext = protectedContent,
            ExpiresAt = notification.ExpiresAt.ToUniversalTime(),
        });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SecurityEmailAddResult.NewlyAdded;
    }
}

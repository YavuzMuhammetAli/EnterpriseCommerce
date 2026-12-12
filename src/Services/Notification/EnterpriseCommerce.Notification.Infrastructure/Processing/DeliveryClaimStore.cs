using System.Data;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Infrastructure.Processing;

/// <summary>
/// Claims due notifications on SQL Server's clock (ADR-040 section 4), the technique of Fulfillment's intake and Payment's
/// worker: every instance may claim, <c>READPAST</c> skips rows another claim or write holds, and the claim sets a lease.
/// A notification is claimable when it is <c>Pending</c> or <c>RetryScheduled</c> and due, or <c>Processing</c> with an
/// expired lease (its holder crashed or stalled).
/// </summary>
/// <remarks>
/// The claim is one <c>UPDATE TOP (n)</c> with a fresh <c>LeaseOwner</c> per claim (the instance and a new GUID). A recovered
/// row is then put through the domain's lease recovery in the same transaction: an attempt that was still in flight becomes
/// <c>Ambiguous</c> and the retry or ambiguity rule applies, and that is written before the claim commits. A recovered
/// notification the domain moved on (a retry, or an operator's attention) is not returned: there is nothing to process now.
/// </remarks>
internal sealed class DeliveryClaimStore(IServiceScopeFactory scopes, RetryPolicy policy, IJitterSource jitter)
{
    // The two candidate scans each use their own filtered index; a UNION ALL of the two oldest batches is cheaper than one OR.
    private const string ClaimSql = """
        DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
        DECLARE @until datetimeoffset(7) = DATEADD(millisecond, @leaseMilliseconds, @now);
        WITH due AS (
            SELECT TOP (@batch) [Id] FROM (
                SELECT [Id], [DueAt] FROM (
                    SELECT TOP (@batch) [Id], [NextAttemptAt] AS [DueAt]
                    FROM [Notifications] WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE [Status] IN ('Pending', 'RetryScheduled') AND [NextAttemptAt] <= @now
                    ORDER BY [NextAttemptAt]) AS [fresh]
                UNION ALL
                SELECT [Id], [DueAt] FROM (
                    SELECT TOP (@batch) [Id], [LeaseUntil] AS [DueAt]
                    FROM [Notifications] WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE [Status] = 'Processing' AND [LeaseUntil] < @now
                    ORDER BY [LeaseUntil]) AS [stale]
            ) AS [candidates]
            ORDER BY [DueAt])
        UPDATE [n]
        SET [Status] = 'Processing', [LeaseOwner] = @owner, [LeaseUntil] = @until
        OUTPUT inserted.[Id], deleted.[Status], deleted.[LeaseOwner], deleted.[LeaseUntil], @now, @until
        FROM [Notifications] AS [n] INNER JOIN due ON [n].[Id] = due.[Id];
        """;

    private const string BacklogSql = """
        SELECT
            (SELECT COUNT_BIG(*) FROM [Notifications] WHERE [Status] IN ('Pending', 'RetryScheduled')),
            COALESCE((SELECT DATEDIFF_BIG(millisecond, MIN([NextAttemptAt]), TODATETIMEOFFSET(SYSUTCDATETIME(), 0))
                      FROM [Notifications]
                      WHERE [Status] IN ('Pending', 'RetryScheduled') AND [NextAttemptAt] <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0)), 0),
            (SELECT COUNT_BIG(*) FROM [Notifications] WHERE [Status] = 'RequiresIntervention');
        """;

    /// <summary>Deletes expired security-email content in bounded steps, so a long outage never holds one huge delete.</summary>
    private const string SweepSql = """
        DELETE TOP (500) FROM [ProtectedContents] WHERE [ExpiresAt] <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
        """;

    /// <summary>
    /// Closes the notifications that waited for an operator past their maximum age: the SQL mirror of
    /// <c>Notification.ExpireIntervention</c> (Failed, <c>intervention-expired</c>, completed now, no due time), with the
    /// encrypted content deleted in the same transaction. Only <c>RequiresIntervention</c> rows are touched, and no attempt row.
    /// </summary>
    private const string ExpireInterventionsSql = """
        DECLARE @now datetimeoffset = TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
        DECLARE @ids TABLE ([Id] uniqueidentifier NOT NULL);
        UPDATE TOP (500) [Notifications]
        SET [Status] = 'Failed', [NextAttemptAt] = NULL, [CompletedAt] = @now, [LastErrorCode] = 'intervention-expired'
        OUTPUT inserted.[Id] INTO @ids
        WHERE [Status] = 'RequiresIntervention' AND [ExpiresAt] <= @now;
        DELETE FROM [ProtectedContents] WHERE [NotificationId] IN (SELECT [Id] FROM @ids);
        SELECT COUNT(*) FROM @ids;
        """;

    /// <summary>The identity of this instance, in every lease owner it hands out (diagnostics only).</summary>
    private readonly string _instance = Guid.NewGuid().ToString("N")[..8];

    public async Task<IReadOnlyList<ClaimedNotification>> ClaimAsync(int batch, TimeSpan lease, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        var owner = $"{_instance}-{Guid.NewGuid():N}";

        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(SqlRunner.SetLockTimeout, cancellationToken);

        var claimed = await SqlRunner.QueryAsync(
            context,
            ClaimSql,
            [
                new SqlParameter("@batch", batch),
                new SqlParameter("@leaseMilliseconds", (int)lease.TotalMilliseconds),
                new SqlParameter("@owner", SqlDbType.VarChar, NotificationAggregate.MaxLeaseOwnerLength) { Value = owner },
            ],
            reader => new Claimed(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetFieldValue<DateTimeOffset>(5)),
            cancellationToken);

        var result = new List<ClaimedNotification>(claimed.Count);
        foreach (var row in claimed)
        {
            if (!string.Equals(row.PreviousStatus, nameof(NotificationStatus.Processing), StringComparison.Ordinal) || !await RecoverAsync(context, row, owner, cancellationToken))
            {
                result.Add(new ClaimedNotification(row.Id, owner));
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>Applies the domain's lease recovery to a row taken over from an expired holder. Returns <see langword="true" /> when the notification moved on.</summary>
    private async Task<bool> RecoverAsync(NotificationDbContext context, Claimed claimed, string owner, CancellationToken cancellationToken)
    {
        var row = await context.Notifications.SingleAsync(n => n.Id == claimed.Id, cancellationToken);
        var attempts = await context.DeliveryAttempts.Where(a => a.NotificationId == claimed.Id).ToListAsync(cancellationToken);

        // The aggregate sees the lease it found, so its own rule decides: an expired Processing lease is recovered, and an
        // attempt still in flight becomes ambiguous.
        var aggregate = NotificationMapper.ToAggregate(row, attempts, (claimed.PreviousOwner, claimed.PreviousUntil));
        var verdict = aggregate.Claim(owner, claimed.Until, claimed.Now, policy, jitter);

        NotificationMapper.Apply(row, aggregate);
        foreach (var attempt in aggregate.DeliveryAttempts)
        {
            NotificationMapper.Apply(attempts.Single(a => a.Number == attempt.Number), attempt);
        }

        return verdict == ClaimResult.Resolved;
    }

    public async Task<NotificationBacklog> CountAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        var rows = await SqlRunner.QueryAsync(
            context,
            BacklogSql,
            [],
            reader => new NotificationBacklog(reader.GetInt64(0), reader.GetInt64(1) / 1000d, reader.GetInt64(2)),
            cancellationToken);
        return rows.Single();
    }

    /// <summary>Deletes the encrypted content past its expiry. Returns how many rows went.</summary>
    public async Task<int> SweepContentAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        var total = 0;
        int deleted;
        do
        {
            deleted = await SqlRunner.ExecuteAsync(context, SweepSql, [], cancellationToken);
            total += deleted;
        }
        while (deleted >= 500 && !cancellationToken.IsCancellationRequested);

        return total;
    }

    /// <summary>Closes the expired <c>RequiresIntervention</c> notifications, in bounded steps. Returns how many were closed.</summary>
    public async Task<int> ExpireInterventionsAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        var total = 0;
        int closed;
        do
        {
            await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            closed = (await SqlRunner.QueryAsync(context, ExpireInterventionsSql, [], reader => reader.GetInt32(0), cancellationToken)).Single();
            await transaction.CommitAsync(cancellationToken);
            total += closed;
        }
        while (closed >= 500 && !cancellationToken.IsCancellationRequested);

        if (total > 0)
        {
            NotificationMetrics.RecordInterventionsExpired(total);
        }

        return total;
    }

    private sealed record Claimed(Guid Id, string PreviousStatus, string? PreviousOwner, DateTimeOffset? PreviousUntil, DateTimeOffset Now, DateTimeOffset Until);
}

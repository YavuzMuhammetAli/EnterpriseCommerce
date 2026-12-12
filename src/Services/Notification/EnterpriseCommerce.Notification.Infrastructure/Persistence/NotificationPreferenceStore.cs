using System.Data;
using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Domain.Preferences;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// The subject's preferences and their audit (ADR-040 section 8). The version of a subject is the number of audited
/// changes it ever made: it moves exactly when a value changes, covers every category, and cannot be reused. A change runs
/// under an application lock on the subject (the subject may have no row yet, so there is no row to lock): it compares the
/// version, applies the change through the domain, and writes the preference and its audit row in one transaction.
/// </summary>
internal sealed class NotificationPreferenceStore(NotificationDbContext context) : IPreferenceStore
{
    private const string VersionSql = "SELECT COUNT_BIG(*) FROM [PreferenceChanges] WHERE [Subject] = @subject";

    private const string AppLockSql = """
        DECLARE @result int;
        EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000;
        SELECT @result;
        """;

    public Task<PreferenceState> GetAsync(string subject, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        return SqlServerFailures.RunAsync(
            nameof(GetAsync),
            async () =>
            {
                // The version first: if a change commits in between, the state is newer than its tag, and the client's next write conflicts safely.
                var version = await ReadVersionAsync(subject, cancellationToken);
                return new PreferenceState(version, await ReadStoredAsync(subject, cancellationToken));
            },
            cancellationToken);
    }

    public Task<PreferenceWriteResult> ChangeAsync(
        string subject,
        NotificationCategory category,
        bool enabled,
        long expectedVersion,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        return SqlServerFailures.RunAsync(
            nameof(ChangeAsync),
            async () =>
            {
                context.ChangeTracker.Clear();
                try
                {
                    return await ChangeOnceAsync(subject, category, enabled, expectedVersion, correlationId, cancellationToken);
                }
                finally
                {
                    context.ChangeTracker.Clear();
                }
            },
            cancellationToken);
    }

    private async Task<PreferenceWriteResult> ChangeOnceAsync(
        string subject,
        NotificationCategory category,
        bool enabled,
        long expectedVersion,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await context.Database.ExecuteSqlRawAsync(SqlRunner.SetLockTimeout, cancellationToken);

        var lockResult = (await SqlRunner.QueryAsync(
            context,
            AppLockSql,
            [new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = "notification-preferences:" + subject }],
            reader => reader.GetInt32(0),
            cancellationToken)).Single();
        if (lockResult < 0)
        {
            throw new DataStoreUnavailableException("The preference lock of the subject could not be taken.");
        }

        var version = await ReadVersionAsync(subject, cancellationToken);
        var stored = await ReadStoredAsync(subject, cancellationToken);
        if (version != expectedVersion)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new PreferenceWriteResult(PreferenceWriteKind.VersionMismatch, new PreferenceState(version, stored));
        }

        var now = await SqlRunner.DatabaseNowAsync(context, cancellationToken);
        var name = category.ToString();
        var row = await context.NotificationPreferences.FirstOrDefaultAsync(p => p.Subject == subject && p.Category == name, cancellationToken);

        PreferenceChange? change;
        if (row is null)
        {
            var created = NotificationPreference.Create(subject, category, enabled, now, correlationId, out change);
            if (created is not null)
            {
                context.NotificationPreferences.Add(new PreferenceRow { Subject = subject, Category = name, Enabled = created.Enabled, UpdatedAt = created.UpdatedAt.ToUniversalTime() });
            }
        }
        else
        {
            var preference = NotificationPreference.Restore(subject, category, row.Enabled, row.UpdatedAt);
            change = preference.SetEnabled(enabled, now, correlationId);
            if (change is not null)
            {
                row.Enabled = preference.Enabled;
                row.UpdatedAt = preference.UpdatedAt.ToUniversalTime();
            }
        }

        if (change is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new PreferenceWriteResult(PreferenceWriteKind.Unchanged, new PreferenceState(version, stored));
        }

        context.PreferenceChanges.Add(new PreferenceChangeRow
        {
            Subject = change.Subject,
            Category = change.Category.ToString(),
            OldValue = change.OldValue,
            NewValue = change.NewValue,
            ChangedAt = change.ChangedAt.ToUniversalTime(),
            CorrelationId = change.CorrelationId,
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var updated = new Dictionary<NotificationCategory, bool>(stored) { [category] = enabled };
        return new PreferenceWriteResult(PreferenceWriteKind.Changed, new PreferenceState(version + 1, updated));
    }

    private async Task<long> ReadVersionAsync(string subject, CancellationToken cancellationToken) =>
        (await SqlRunner.QueryAsync(
            context,
            VersionSql,
            [new SqlParameter("@subject", SqlDbType.NVarChar, 128) { Value = subject }],
            reader => reader.GetInt64(0),
            cancellationToken)).Single();

    private async Task<Dictionary<NotificationCategory, bool>> ReadStoredAsync(string subject, CancellationToken cancellationToken)
    {
        var rows = await context.NotificationPreferences.AsNoTracking().Where(p => p.Subject == subject).ToListAsync(cancellationToken);
        var stored = new Dictionary<NotificationCategory, bool>();
        foreach (var row in rows)
        {
            if (NotificationCategories.TryParse(row.Category, out var parsed))
            {
                stored[parsed] = row.Enabled;
            }
        }

        return stored;
    }
}

using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Domain.Preferences;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Application.Delivery;

/// <summary>
/// What the delivery worker needs from the database. The claim batch itself (<c>UPDATE TOP (n) ... UPDLOCK, READPAST</c>) is
/// Infrastructure; the processor starts with a notification the worker already holds under a lease. No transaction stays open
/// while an HTTP or an SMTP call runs: each method below is one short write.
/// </summary>
/// <remarks>Every method may throw <see cref="DataStoreUnavailableException" />. The processor lets it pass: the lease expires and the row is recovered.</remarks>
public interface INotificationWorkStore
{
    /// <summary>The notification, or <see langword="null" /> when it does not exist.</summary>
    Task<NotificationAggregate?> LoadAsync(Guid notificationId, CancellationToken cancellationToken);

    /// <summary>The encrypted content of a security email, or <see langword="null" /> when the row is gone (purged, expired, never written).</summary>
    Task<byte[]?> GetProtectedContentAsync(Guid notificationId, CancellationToken cancellationToken);

    /// <summary>
    /// Persists what the notification's last mutations changed (its status, lease fields, counters and appended attempts), and
    /// inserts <paramref name="newNotifications" /> (the children of a fan-out; a key that exists is skipped), in one
    /// transaction, <b>only while the stored row is still <c>Processing</c> under <paramref name="leaseOwner" /></b>. A
    /// transition to a terminal state of a security email also deletes its protected content in that transaction (ADR-042 section 4).
    /// </summary>
    /// <returns><see langword="false" /> when the lease was lost: nothing was written and the result is discarded.</returns>
    Task<bool> SaveAsync(
        NotificationAggregate notification,
        string leaseOwner,
        IReadOnlyList<NotificationAggregate> newNotifications,
        CancellationToken cancellationToken);
}

/// <summary>The stored optional-category choices and the version that covers all of a subject's preferences.</summary>
/// <param name="Version">0 for a subject that never changed anything. It changes whenever any category changes (the API's <c>ETag</c>).</param>
/// <param name="Stored">The explicit choices only.</param>
public sealed record PreferenceState(long Version, IReadOnlyDictionary<NotificationCategory, bool> Stored)
{
    public static PreferenceState None { get; } = new(0, new Dictionary<NotificationCategory, bool>());

    public bool IsEnabled(NotificationCategory category) =>
        PreferencePolicy.IsEnabled(category, Stored.TryGetValue(category, out var value) ? value : null);
}

public enum PreferenceWriteKind
{
    /// <summary>The value changed, the audit record was written and the version moved.</summary>
    Changed = 0,

    /// <summary>The value already held: nothing was written, the version is unchanged.</summary>
    Unchanged = 1,

    /// <summary>The expected version is not the current one: nothing was written.</summary>
    VersionMismatch = 2,
}

public sealed record PreferenceWriteResult(PreferenceWriteKind Kind, PreferenceState State);

/// <summary>Preferences, with the audit record of every change.</summary>
public interface IPreferenceStore
{
    Task<PreferenceState> GetAsync(string subject, CancellationToken cancellationToken);

    /// <summary>
    /// Under the subject's row lock: compares <paramref name="expectedVersion" /> with the current version, then applies the
    /// change through <see cref="NotificationPreference" /> and writes the <see cref="PreferenceChange" /> it returns, atomically.
    /// </summary>
    Task<PreferenceWriteResult> ChangeAsync(
        string subject,
        NotificationCategory category,
        bool enabled,
        long expectedVersion,
        string? correlationId,
        CancellationToken cancellationToken);
}

/// <summary>Writes the rows a consumer stages. Inside the inbox's transaction it only inserts (ADR-044 section 6).</summary>
public interface INotificationStagingStore
{
    /// <returns><see langword="false" /> when the idempotency key exists: the notification exists, and the insert is a no-op.</returns>
    Task<bool> TryAddAsync(NotificationAggregate notification, CancellationToken cancellationToken);
}

/// <summary>The notification of an earlier request with the same key.</summary>
public sealed record ExistingSecurityEmail(Guid NotificationId, NotificationStatus Status, string Fingerprint);

public sealed record SecurityEmailAddResult(bool Added, ExistingSecurityEmail? Existing)
{
    public static SecurityEmailAddResult NewlyAdded { get; } = new(true, null);

    public static SecurityEmailAddResult AlreadyThere(ExistingSecurityEmail existing) => new(false, existing);
}

/// <summary>The security-email intake's writes (ADR-042 section 3).</summary>
public interface ISecurityEmailStore
{
    Task<ExistingSecurityEmail?> FindAsync(string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>
    /// Inserts the notification, its encrypted content (expiring with <see cref="NotificationAggregate.ExpiresAt" />) and the
    /// request fingerprint in one transaction. A key that exists answers <see cref="SecurityEmailAddResult.AlreadyThere" />
    /// (a concurrent request won) and writes nothing.
    /// </summary>
    Task<SecurityEmailAddResult> AddAsync(
        NotificationAggregate notification,
        byte[] protectedContent,
        string fingerprint,
        CancellationToken cancellationToken);
}

/// <summary>The customer's own history. Both reads are scoped by the subject: the store never returns another subject's row.</summary>
public interface INotificationQueryStore
{
    /// <summary>The subject's notifications, newest first (creation time, then ID), security emails excluded by construction (they have no subject).</summary>
    Task<Page<NotificationAggregate>> ListAsync(string subject, PageRequest page, CancellationToken cancellationToken);

    Task<NotificationAggregate?> FindAsync(string subject, Guid notificationId, CancellationToken cancellationToken);
}

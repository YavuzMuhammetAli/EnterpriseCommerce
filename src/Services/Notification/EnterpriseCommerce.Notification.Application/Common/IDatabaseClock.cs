namespace EnterpriseCommerce.Notification.Application.Common;

/// <summary>
/// The time that schedules and leases, read from the database (ADR-040 section 4). Instances never compare their own clocks,
/// so clock skew between them does not matter. <see cref="DateTime.UtcNow" /> never schedules a notification.
/// </summary>
public interface IDatabaseClock
{
    Task<DateTimeOffset> GetUtcNowAsync(CancellationToken cancellationToken);
}

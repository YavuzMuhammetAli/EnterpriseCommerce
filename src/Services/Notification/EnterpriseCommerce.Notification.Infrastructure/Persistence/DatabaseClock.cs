using EnterpriseCommerce.Notification.Application.Common;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>SQL Server's UTC clock (ADR-040 section 4): instances never compare their own clocks.</summary>
internal sealed class DatabaseClock(NotificationDbContext context) : IDatabaseClock
{
    public async Task<DateTimeOffset> GetUtcNowAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await SqlRunner.DatabaseNowAsync(context, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && SqlServerErrors.IsSqlServerFailure(exception))
        {
            throw new DataStoreUnavailableException("The Notification database clock could not be read.", exception);
        }
    }
}

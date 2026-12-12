using EnterpriseCommerce.Notification.Application.Common;
using Microsoft.Data.SqlClient;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>Classification of SQL Server errors, and the retry of the short transactions every store runs.</summary>
internal static class SqlServerFailures
{
    /// <summary>The deadlock victim error.</summary>
    public const int Deadlock = 1205;

    /// <summary>The lock request timed out (<c>SET LOCK_TIMEOUT</c>).</summary>
    public const int LockTimeout = 1222;

    /// <summary>A transaction is tried at most this many times (deadlocks only).</summary>
    public const int MaxAttempts = 3;

    public static bool IsDeadlock(Exception exception) => HasError(exception, number => number == Deadlock);

    public static bool IsUniqueViolation(Exception exception) => HasError(exception, number => number is 2601 or 2627);

    public static bool IsLockTimeout(Exception exception) => HasError(exception, number => number == LockTimeout);

    private static bool HasError(Exception exception, Func<int, bool> predicate)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql && sql.Errors.Cast<SqlError>().Any(error => predicate(error.Number)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs <paramref name="work" /> and retries it as a whole after a deadlock. Any other SQL Server failure (unreachable,
    /// timed out, a lock that could not be had) becomes <see cref="DataStoreUnavailableException" />, which the ports document.
    /// </summary>
    public static async Task<T> RunAsync<T>(string operation, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await work();
            }
            catch (Exception exception) when (exception is not OperationCanceledException && IsDeadlock(exception) && attempt < MaxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds((25 * Math.Pow(2, attempt - 1)) + Random.Shared.Next(0, 25)), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not DataStoreUnavailableException && SqlServerErrors.IsSqlServerFailure(exception))
            {
                throw new DataStoreUnavailableException($"The Notification database could not complete '{operation}'.", exception);
            }
        }
    }
}

using EnterpriseCommerce.Fulfillment.Application.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.Persistence;

/// <summary>Connection settings of the Fulfillment SQL Server database (database per service, ADR-003 and ADR-011).</summary>
internal sealed class FulfillmentDatabaseOptions
{
    /// <summary>
    /// Configuration key: <c>ConnectionStrings:FulfillmentDatabase</c> (environment variable <c>ConnectionStrings__FulfillmentDatabase</c>).
    /// Never committed.
    /// </summary>
    public const string ConnectionStringName = "FulfillmentDatabase";

    public string? ConnectionString { get; set; }
}

/// <summary>SQL Server error classification.</summary>
internal static class SqlServerErrors
{
    /// <summary>Violation of a PRIMARY KEY or UNIQUE constraint.</summary>
    public const int UniqueConstraintViolation = 2627;

    /// <summary>Cannot insert a duplicate key row (unique index).</summary>
    public const int UniqueIndexViolation = 2601;

    /// <summary>The transaction was chosen as a deadlock victim and rolled back.</summary>
    public const int Deadlock = 1205;

    /// <summary>A lock request timed out (<c>SET LOCK_TIMEOUT</c>).</summary>
    public const int LockTimeout = 1222;

    /// <summary>A CHECK constraint rejected a value: a backstop of a domain rule.</summary>
    public const int CheckConstraintViolation = 547;

    public static bool IsDeadlock(Exception exception) => HasError(exception, Deadlock);

    public static bool IsUniqueViolation(Exception exception) =>
        HasError(exception, UniqueConstraintViolation) || HasError(exception, UniqueIndexViolation);

    /// <summary>The name of the index or constraint a unique violation names, when SQL Server's message carries it.</summary>
    public static bool ViolatesIndex(Exception exception, string indexName) =>
        IsUniqueViolation(exception)
        && FindSqlException(exception) is { } sqlException
        && sqlException.Message.Contains(indexName, StringComparison.Ordinal);

    /// <summary>Whether the failure came from SQL Server or the SQL client (including connection failures and timeouts).</summary>
    public static bool IsSqlServerFailure(Exception exception) =>
        FindSqlException(exception) is not null || exception is TimeoutException || exception.InnerException is TimeoutException;

    private static bool HasError(Exception exception, int number) =>
        FindSqlException(exception) is { } sqlException
        && (sqlException.Number == number || sqlException.Errors.Cast<SqlError>().Any(error => error.Number == number));

    private static SqlException? FindSqlException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sqlException)
            {
                return sqlException;
            }
        }

        return null;
    }

    /// <summary>
    /// Runs a database read and turns every SQL Server failure into <see cref="DataStoreUnavailableException"/>
    /// (answered with <c>503</c>). Cancellation and programming errors pass through unchanged.
    /// </summary>
    public static async Task<T> GuardAsync<T>(string operation, Func<Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        try
        {
            return await work();
        }
        catch (Exception exception) when (exception is not OperationCanceledException && IsSqlServerFailure(exception))
        {
            throw new DataStoreUnavailableException($"The Fulfillment database could not complete '{operation}'.", exception);
        }
    }
}

/// <summary>Applies the Fulfillment EF Core migrations. Used at startup in Development only, behind an explicit flag.</summary>
public static class FulfillmentDatabaseMigrator
{
    public static async Task ApplyFulfillmentMigrationsAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);

        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
        await context.Database.MigrateAsync(cancellationToken);
    }
}

/// <summary>
/// Design-time factory for <c>dotnet ef migrations</c>. Generating a migration needs no connection. Commands that
/// connect take the connection string from <c>EC_FULFILLMENT_DESIGN_CONNECTION</c> or <c>--connection</c>; none is stored
/// in the repository.
/// </summary>
internal sealed class FulfillmentDbContextDesignTimeFactory : IDesignTimeDbContextFactory<FulfillmentDbContext>
{
    public FulfillmentDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("EC_FULFILLMENT_DESIGN_CONNECTION");
        var builder = new DbContextOptionsBuilder<FulfillmentDbContext>();

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            builder.UseSqlServer();
        }
        else
        {
            builder.UseSqlServer(connectionString);
        }

        return new FulfillmentDbContext(builder.Options);
    }
}

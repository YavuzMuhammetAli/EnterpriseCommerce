using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>Connection settings of the Notification SQL Server database (database per service, ADR-003 and ADR-011).</summary>
internal sealed class NotificationDatabaseOptions
{
    /// <summary>
    /// Configuration key: <c>ConnectionStrings:NotificationDatabase</c> (environment variable <c>ConnectionStrings__NotificationDatabase</c>).
    /// Never committed.
    /// </summary>
    public const string ConnectionStringName = "NotificationDatabase";

    public string? ConnectionString { get; set; }
}

/// <summary>SQL Server error classification.</summary>
internal static class SqlServerErrors
{
    /// <summary>Whether the failure came from SQL Server or the SQL client (including connection failures and timeouts).</summary>
    public static bool IsSqlServerFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException)
            {
                return true;
            }
        }

        return exception is TimeoutException || exception.InnerException is TimeoutException;
    }
}

/// <summary>Applies the Notification EF Core migrations. Used at startup in Development only, behind an explicit flag.</summary>
public static class NotificationDatabaseMigrator
{
    public static async Task ApplyNotificationMigrationsAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);

        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
        await context.Database.MigrateAsync(cancellationToken);
    }
}

/// <summary>
/// Design-time factory for <c>dotnet ef migrations</c>. Generating a migration needs no connection. Commands that
/// connect take the connection string from <c>EC_NOTIFICATION_DESIGN_CONNECTION</c> or <c>--connection</c>; none is stored
/// in the repository.
/// </summary>
internal sealed class NotificationDbContextDesignTimeFactory : IDesignTimeDbContextFactory<NotificationDbContext>
{
    public NotificationDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("EC_NOTIFICATION_DESIGN_CONNECTION");
        var builder = new DbContextOptionsBuilder<NotificationDbContext>();

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            builder.UseSqlServer();
        }
        else
        {
            builder.UseSqlServer(connectionString);
        }

        return new NotificationDbContext(builder.Options);
    }
}

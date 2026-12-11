using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

/// <summary>
/// A throwaway Notification database on a real SQL Server, created from the migrations and dropped afterwards.
/// </summary>
/// <remarks>
/// <para>The server comes from <c>EC_TEST_SQLSERVER</c> (a connection string without a database name), for example:</para>
/// <list type="bullet">
/// <item>Compose (<c>docker compose --profile sqlserver up -d --wait</c>):
/// <c>Server=127.0.0.1,1433;User ID=sa;Password=&lt;MSSQL_SA_PASSWORD from deploy/docker/.env&gt;;TrustServerCertificate=true</c></item>
/// <item>LocalDB: <c>Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true</c></item>
/// </list>
/// <para>
/// Without it, SQL-backed tests are skipped with a reason. CI sets <c>EC_REQUIRE_INFRA_TESTS=true</c>, which turns that
/// skip into a failure, so infrastructure tests can never silently disappear from CI.
/// </para>
/// </remarks>
public class SqlServerTestDatabase : IAsyncLifetime
{
    public const string ServerVariable = "EC_TEST_SQLSERVER";

    private readonly string? _serverConnectionString = Environment.GetEnvironmentVariable(ServerVariable);
    private readonly string _databaseName = $"ec_notification_test_{Guid.NewGuid():N}";

    /// <summary>Whether <see cref="InitializeAsync"/> creates the database from the migrations. See <see cref="UnmigratedSqlServerTestDatabase"/>.</summary>
    protected virtual bool MigrateOnInitialize => true;

    public string ConnectionString { get; private set; } = string.Empty;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_serverConnectionString);

    /// <summary>Skips the calling test when no SQL Server is configured, or fails it when infrastructure tests are required.</summary>
    public void RequireAvailable()
    {
        if (!IsConfigured)
        {
            Infra.SkipOrFail($"SQL Server integration test: set {ServerVariable} to a SQL Server connection string (see SqlServerTestDatabase).");
        }
    }

    internal NotificationDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<NotificationDbContext>().UseSqlServer(ConnectionString).Options);

    /// <summary>Runs a SQL statement against the test database (test-only setup or a direct check of a constraint).</summary>
    public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>Every row of a query, as dictionaries of column values (test inspection only).</summary>
    public async Task<List<Dictionary<string, object?>>> RowsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var rows = new List<Dictionary<string, object?>>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    public async ValueTask InitializeAsync()
    {
        if (!IsConfigured)
        {
            return;
        }

        ConnectionString = new SqlConnectionStringBuilder(_serverConnectionString) { InitialCatalog = _databaseName }.ConnectionString;

        if (!MigrateOnInitialize)
        {
            return;
        }

        // Migration from an empty database: the database does not exist before this call.
        await using var context = CreateContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (!IsConfigured)
        {
            return;
        }

        SqlConnection.ClearAllPools();
        var master = new SqlConnectionStringBuilder(_serverConnectionString) { InitialCatalog = "master" }.ConnectionString;

        await using var connection = new SqlConnection(master);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();

        // The name is generated above from a GUID, never from input. QUOTENAME guards the dynamic statement anyway.
        command.CommandText = """
            DECLARE @name sysname = @databaseName;
            IF DB_ID(@name) IS NOT NULL
            BEGIN
                DECLARE @sql nvarchar(max) =
                    N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@name) + N';';
                EXEC (@sql);
            END
            """;
        command.Parameters.AddWithValue("@databaseName", _databaseName);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// A database name that is reserved and dropped afterwards, but not created: the host under test creates it
/// (<c>ApplyMigrationsAtStartup</c>).
/// </summary>
public sealed class UnmigratedSqlServerTestDatabase : SqlServerTestDatabase
{
    protected override bool MigrateOnInitialize => false;
}

/// <summary>The skip-or-fail rule of every infrastructure test (docs/testing/README.md).</summary>
public static class Infra
{
    public const string RequireVariable = "EC_REQUIRE_INFRA_TESTS";

    public static void SkipOrFail(string message)
    {
        if (string.Equals(Environment.GetEnvironmentVariable(RequireVariable), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Fail($"{RequireVariable} is set but the infrastructure is not configured. {message}");
        }

        Assert.Skip(message);
    }
}

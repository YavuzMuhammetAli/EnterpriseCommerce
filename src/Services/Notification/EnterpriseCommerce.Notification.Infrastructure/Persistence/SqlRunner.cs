using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace EnterpriseCommerce.Notification.Infrastructure.Persistence;

/// <summary>
/// Runs a statement on the context's own connection and, when one is open, its transaction. The statements that need table
/// hints or SQL Server's clock are written as SQL; everything else goes through the model.
/// </summary>
internal static class SqlRunner
{
    public static async Task<List<T>> QueryAsync<T>(
        DbContext context,
        string sql,
        IEnumerable<SqlParameter> parameters,
        Func<DbDataReader, T> map,
        CancellationToken cancellationToken)
    {
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = CreateCommand(context, sql, parameters);
            var rows = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(map(reader));
            }

            return rows;
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    public static async Task<int> ExecuteAsync(DbContext context, string sql, IEnumerable<SqlParameter> parameters, CancellationToken cancellationToken)
    {
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = CreateCommand(context, sql, parameters);
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    public static async Task<DateTimeOffset> DatabaseNowAsync(DbContext context, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(
            context,
            "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0)",
            [],
            reader => reader.GetFieldValue<DateTimeOffset>(0),
            cancellationToken);
        return rows.Single();
    }

    /// <summary>The statement every short transaction starts with: a lock that cannot be had in 5 seconds fails instead of hanging.</summary>
    public const string SetLockTimeout = "SET LOCK_TIMEOUT 5000";

    private static DbCommand CreateCommand(DbContext context, string sql, IEnumerable<SqlParameter> parameters)
    {
        var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        command.Transaction = context.Database.CurrentTransaction?.GetDbTransaction();
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        return command;
    }
}

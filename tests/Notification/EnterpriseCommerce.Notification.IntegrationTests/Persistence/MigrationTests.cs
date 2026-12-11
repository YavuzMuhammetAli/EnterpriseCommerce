using EnterpriseCommerce.Notification.Infrastructure.Persistence.Migrations;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EnterpriseCommerce.Notification.IntegrationTests.Persistence;

/// <summary>The schema, created by the migrations from an empty database (M1: the processed-event records only).</summary>
public sealed class MigrationTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task TheMigrations_CreateTheSchema_AndLeaveNothingPending()
    {
        database.RequireAvailable();

        await using var context = database.CreateContext();
        var applied = await context.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);

        Assert.Contains(applied, name => name.EndsWith("_InitialMessaging", StringComparison.Ordinal));
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));

        var tables = await database.RowsAsync(
            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_NAME <> '__EFMigrationsHistory' ORDER BY TABLE_NAME");
        Assert.Equal(["ProcessedEvents"], tables.Select(row => (string)row["TABLE_NAME"]!));
    }

    [Fact]
    public async Task TheProcessedEvents_KeyIsTheConsumerAndTheEvent()
    {
        database.RequireAvailable();

        var keyColumns = await database.RowsAsync(
            "SELECT c.name FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id "
            + "JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id "
            + "WHERE i.is_primary_key = 1 AND i.object_id = OBJECT_ID('ProcessedEvents') ORDER BY ic.key_ordinal");

        Assert.Equal(["Consumer", "EventId"], keyColumns.Select(row => (string)row["name"]!));
    }

    [Fact]
    public async Task NotificationHasNoOutbox()
    {
        // Notification publishes nothing (ADR-040 section 1).
        database.RequireAvailable();

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'OutboxMessages'"));
    }
}

/// <summary>The target of a full rollback (EF Core's name for the state before the first migration).</summary>
internal static class MigrationTargets
{
    public const string None = "0";
}

/// <summary>Down is a rollback of an empty database only: processed-event records are never discarded (ADR-023 section 7).</summary>
public sealed class MigrationDownTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task Down_RefusesWhileProcessedEventsExist_AndChangesNothing()
    {
        database.RequireAvailable();
        await database.ExecuteAsync(
            "INSERT INTO ProcessedEvents (Consumer, EventId, EventType, EventVersion, ProcessedAt) VALUES ('notification.orders', @id, 'OrderConfirmed', 1, SYSDATETIMEOFFSET())",
            ("@id", Guid.CreateVersion7()));

        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();
        var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(MigrationTargets.None, TestContext.Current.CancellationToken));

        Assert.Equal(InitialMessaging.MessagingDataExistsError, error.Number);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents"));
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }
}

public sealed class MigrationDownEmptyTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task Down_OfAnEmptyDatabase_DropsTheSchemaAndUpRestoresIt()
    {
        database.RequireAvailable();
        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();

        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'ProcessedEvents'"));

        await migrator.MigrateAsync(MigrationTargets.None, TestContext.Current.CancellationToken);
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'ProcessedEvents'"));

        await migrator.MigrateAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'ProcessedEvents'"));
    }
}

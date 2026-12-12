using EnterpriseCommerce.Notification.Infrastructure.Persistence.Migrations;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EnterpriseCommerce.Notification.IntegrationTests.Persistence;

/// <summary>The schema, created by the migrations from an empty database.</summary>
public sealed class MigrationTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task TheMigrations_CreateTheSchema_AndLeaveNothingPending()
    {
        database.RequireAvailable();

        await using var context = database.CreateContext();
        var applied = await context.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);

        Assert.Contains(applied, name => name.EndsWith("_InitialMessaging", StringComparison.Ordinal));
        Assert.Contains(applied, name => name.EndsWith("_NotificationSchema", StringComparison.Ordinal));
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));

        var tables = await database.RowsAsync(
            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_NAME <> '__EFMigrationsHistory' ORDER BY TABLE_NAME");
        Assert.Equal(
            ["DeliveryAttempts", "NotificationPreferences", "Notifications", "PreferenceChanges", "ProcessedEvents", "ProtectedContents"],
            tables.Select(row => (string)row["TABLE_NAME"]!));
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
public sealed class MigrationDownProcessedEventsTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task Down_RefusesWhileProcessedEventsExist_AndLeavesThemAlone()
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

        // The notification schema (empty) went down in its own step before the guard of the first migration refused.
        Assert.Equal(["20261212093242_NotificationSchema"], (await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken)).ToArray());
    }
}

/// <summary>The notification schema's Down refuses while notifications, preferences or their audit exist, and changes nothing.</summary>
public sealed class MigrationDownNotificationsTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task Down_RefusesWhileNotificationsExist_AndChangesNothing()
    {
        database.RequireAvailable();
        await Seed.InsertAsync(database, Seed.Customer(DateTimeOffset.UtcNow));

        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();
        var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync("20261211200528_InitialMessaging", TestContext.Current.CancellationToken));

        Assert.Equal(NotificationSchema.NotificationDataExistsError, error.Number);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications"));
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }
}

public sealed class MigrationDownPreferencesTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task Down_RefusesWhilePreferencesExist()
    {
        database.RequireAvailable();
        await database.ExecuteAsync(
            "INSERT INTO NotificationPreferences (Subject, Category, Enabled, UpdatedAt) VALUES ('subject-1', 'MerchantOrderActivity', 0, SYSDATETIMEOFFSET())");

        await using var context = database.CreateContext();
        var error = await Assert.ThrowsAsync<SqlException>(() => context.GetService<IMigrator>().MigrateAsync("20261211200528_InitialMessaging", TestContext.Current.CancellationToken));

        Assert.Equal(NotificationSchema.NotificationDataExistsError, error.Number);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM NotificationPreferences"));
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

        Assert.Equal(6, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name <> '__EFMigrationsHistory'"));

        await migrator.MigrateAsync(MigrationTargets.None, TestContext.Current.CancellationToken);
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name <> '__EFMigrationsHistory'"));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.triggers"));

        await migrator.MigrateAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(6, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name <> '__EFMigrationsHistory'"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.triggers"));
    }
}

/// <summary>The indexes of the schema: exactly the planned ones, each with its filter (no redundant index).</summary>
public sealed class SchemaIndexTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task TheNotificationIndexes_AreThePlannedOnes()
    {
        database.RequireAvailable();
        var rows = await database.RowsAsync(
            "SELECT i.name, ISNULL(i.filter_definition, '') AS filter FROM sys.indexes i WHERE i.object_id = OBJECT_ID('Notifications') AND i.type > 0 ORDER BY i.name");

        Assert.Equal(
            [
                "IX_Notifications_Intervention",
                "IX_Notifications_LeaseUntil",
                "IX_Notifications_NextAttemptAt",
                "IX_Notifications_RecipientSubject_CreatedAt",
                "PK_Notifications",
                "UX_Notifications_IdempotencyKey",
            ],
            rows.Select(row => (string)row["name"]!));
        Assert.Contains("Pending", (string)rows.Single(row => (string)row["name"]! == "IX_Notifications_NextAttemptAt")["filter"]!);
        Assert.Contains("Processing", (string)rows.Single(row => (string)row["name"]! == "IX_Notifications_LeaseUntil")["filter"]!);
        Assert.Contains("RecipientSubject", (string)rows.Single(row => (string)row["name"]! == "IX_Notifications_RecipientSubject_CreatedAt")["filter"]!);
    }

    [Fact]
    public async Task TheIdentifyingColumns_AreBinaryCollated()
    {
        database.RequireAvailable();
        var collations = await database.RowsAsync(
            "SELECT OBJECT_NAME(object_id) AS t, name, collation_name FROM sys.columns WHERE collation_name LIKE '%BIN2' ORDER BY 1, 2");

        Assert.Equal(
            new[] { "NotificationPreferences.Subject", "Notifications.IdempotencyKey", "Notifications.RecipientSubject", "PreferenceChanges.Subject" },
            collations.Select(row => $"{row["t"]}.{row["name"]}").Order(StringComparer.Ordinal));
    }
}

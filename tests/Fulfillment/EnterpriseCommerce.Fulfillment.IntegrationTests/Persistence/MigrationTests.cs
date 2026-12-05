using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Persistence;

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
        Assert.Contains(applied, name => name.EndsWith("_FulfillmentSchema", StringComparison.Ordinal));
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));

        var tables = await database.RowsAsync(
            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_NAME <> '__EFMigrationsHistory' ORDER BY TABLE_NAME");
        Assert.Equal(
            ["FulfillmentLines", "Fulfillments", "FulfillmentTransitions", "OrderIntakes", "OutboxMessages", "ProcessedEvents", "Shipments"],
            tables.Select(row => (string)row["TABLE_NAME"]!));
    }

    [Fact]
    public async Task TheIndexesAndTriggers_AreThoseOfTheDesign()
    {
        database.RequireAvailable();

        var indexes = (await database.RowsAsync("SELECT name, is_unique, filter_definition FROM sys.indexes WHERE name LIKE 'UX[_]%' OR name LIKE 'IX[_]%'"))
            .ToDictionary(row => (string)row["name"]!, row => row);

        Assert.True((bool)indexes["UX_Fulfillments_OrderId"]["is_unique"]!);
        Assert.True((bool)indexes["UX_Shipments_FulfillmentId"]["is_unique"]!);
        Assert.Contains("TenantId", await IndexColumnsAsync("IX_Fulfillments_TenantId_Status_CreatedAt"));
        Assert.Equal(["TenantId", "Status", "CreatedAt"], await IndexColumnsAsync("IX_Fulfillments_TenantId_Status_CreatedAt"));
        Assert.Equal("([State]='AwaitingSnapshot')", (string)indexes["IX_OrderIntakes_NextAttemptAt"]["filter_definition"]!);

        var triggers = await database.RowsAsync("SELECT name FROM sys.triggers WHERE is_instead_of_trigger = 1 ORDER BY name");
        Assert.Equal(["TR_FulfillmentLines_Immutable", "TR_FulfillmentTransitions_AppendOnly"], triggers.Select(row => (string)row["name"]!));

        var rowVersion = await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('Fulfillments') AND name = 'RowVersion' AND system_type_id = TYPE_ID('timestamp')");
        Assert.Equal(1, rowVersion);
    }

    private async Task<List<string>> IndexColumnsAsync(string index) =>
        [.. (await database.RowsAsync(
            "SELECT c.name FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id "
            + "JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE i.name = @n ORDER BY ic.key_ordinal",
            ("@n", index))).Select(row => (string)row["name"]!)];
}

using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Persistence;

/// <summary>The foundation schema: the shared outbox and inbox tables, created by the migration from an empty database.</summary>
public sealed class MigrationTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task TheInitialMigration_CreatesTheOutboxAndTheInbox_AndLeavesNothingPending()
    {
        database.RequireAvailable();

        await using var context = database.CreateContext();
        var applied = await context.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);

        Assert.Contains(applied, name => name.EndsWith("_InitialMessaging", StringComparison.Ordinal));
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));

        var tables = await database.RowsAsync(
            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_NAME <> '__EFMigrationsHistory' ORDER BY TABLE_NAME");
        Assert.Equal(["OutboxMessages", "ProcessedEvents"], tables.Select(row => (string)row["TABLE_NAME"]!));
    }
}

using EnterpriseCommerce.Fulfillment.Infrastructure.Persistence.Migrations;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Persistence;

/// <summary>Down is a rollback of an empty database only (ADR-037 section 9).</summary>
public sealed class MigrationDownTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private const string PreviousMigration = "20261205150721_InitialMessaging";

    [Fact]
    public async Task Down_RefusesWhileFulfillmentsExist_AndChangesNothing()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        await harness.SeedAtAsync(EnterpriseCommerce.Fulfillment.Domain.Fulfillments.FulfillmentStatus.Pending);

        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();
        var error = await Assert.ThrowsAsync<SqlException>(() => migrator.MigrateAsync(PreviousMigration, TestContext.Current.CancellationToken));

        Assert.Equal(FulfillmentSchema.FulfillmentDataExistsError, error.Number);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments"));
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

        await migrator.MigrateAsync("20261205150721_InitialMessaging", TestContext.Current.CancellationToken);
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'Fulfillments'"));

        await migrator.MigrateAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = 'Fulfillments'"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.triggers WHERE is_instead_of_trigger = 1"));
    }
}

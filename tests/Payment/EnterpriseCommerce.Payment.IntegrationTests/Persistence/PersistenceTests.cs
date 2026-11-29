using EnterpriseCommerce.Payment.Infrastructure.Persistence.Migrations;
using EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EnterpriseCommerce.Payment.IntegrationTests.Persistence;

/// <summary>
/// The Payment schema on SQL Server 2022 (ADR-034 section 8): the migrations from an empty database, the unique rules,
/// the append-only history, the database backstops of the domain rules, the simulator's ledger, and a Down that never
/// discards money.
/// </summary>
public sealed class PersistenceTests(PaymentApiFixture fixture) : IClassFixture<PaymentApiFixture>
{
    [Fact]
    public async Task TheMigrations_CreateEveryTable_IndexAndTrigger_WithNothingPending()
    {
        fixture.RequireAvailable();
        await using var context = fixture.Database.CreateContext();

        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        foreach (var table in new[] { "dbo.Payments", "dbo.ProviderOperations", "dbo.PaymentTransitions", "dbo.OrderClosures", "dbo.OutboxMessages", "dbo.ProcessedEvents", "simulator.Operations" })
        {
            Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name + '.' + t.name = @name", ("@name", table)));
        }

        foreach (var index in new[] { "UX_Payments_OrderId", "UX_Payments_ClientId_IdempotencyKey", "IX_Payments_NextAttemptAt", "UX_ProviderOperations_IdempotencyKey", "UX_ProviderOperations_PaymentId_Kind_Sequence" })
        {
            Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE name = @name", ("@name", index)));
        }

        Assert.Equal(1, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM sys.triggers WHERE name = 'TR_PaymentTransitions_AppendOnly'"));
        Assert.Equal("decimal(19,2)", await fixture.Database.ScalarAsync<string>(
            "SELECT TYPE_NAME(c.system_type_id) + '(' + CAST(c.precision AS varchar) + ',' + CAST(c.scale AS varchar) + ')' FROM sys.columns c WHERE c.object_id = OBJECT_ID('dbo.Payments') AND c.name = 'Amount'"));
    }

    [Fact]
    public async Task TheHistory_IsAppendOnly()
    {
        fixture.RequireAvailable();
        var id = await fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer()));

        var update = await Assert.ThrowsAsync<SqlException>(() => fixture.Database.ExecuteAsync("UPDATE PaymentTransitions SET Reason = 'x' WHERE PaymentId = @id", ("@id", id)));
        var delete = await Assert.ThrowsAsync<SqlException>(() => fixture.Database.ExecuteAsync("DELETE FROM PaymentTransitions WHERE PaymentId = @id", ("@id", id)));

        Assert.Equal((50301, 50301), (update.Number, delete.Number));
        Assert.Equal(2, (await fixture.TransitionsAsync(id)).Count);
    }

    public static TheoryData<string> RefusedPaymentUpdates() =>
    [
        "UPDATE Payments SET Status = 'Paid' WHERE Id = @id",
        "UPDATE Payments SET Amount = 0 WHERE Id = @id",
        "UPDATE Payments SET Currency = 'XXX' WHERE Id = @id",
        "UPDATE Payments SET Status = 'Failed', FailureReason = NULL, CompletedAt = SYSUTCDATETIME(), NextAttemptAt = NULL WHERE Id = @id",
        "UPDATE Payments SET Status = 'Refunded', CompletedAt = NULL WHERE Id = @id",
        "UPDATE Payments SET Status = 'RequiresIntervention', InterventionReason = NULL WHERE Id = @id",
        "UPDATE Payments SET PaymentMethod = '4111 1111 1111 1111' WHERE Id = @id",
        "UPDATE Payments SET OrderOutcome = 'Shipped' WHERE Id = @id",
    ];

    [Theory]
    [MemberData(nameof(RefusedPaymentUpdates))]
    public async Task TheDatabase_RefusesAPaymentThatBreaksADomainRule(string sql)
    {
        fixture.RequireAvailable();
        var id = await fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer()));

        var refused = await Assert.ThrowsAsync<SqlException>(() => fixture.Database.ExecuteAsync(sql, ("@id", id)));

        Assert.Equal(547, refused.Number);
    }

    [Fact]
    public async Task AnOperationKey_IsUniqueAcrossPayments()
    {
        fixture.RequireAvailable();
        var id = await fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer()));
        var other = await fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer()));

        var duplicate = await Assert.ThrowsAsync<SqlException>(() => fixture.Database.ExecuteAsync(
            "UPDATE ProviderOperations SET IdempotencyKey = @key WHERE PaymentId = @other",
            ("@key", $"charge-{id:D}"),
            ("@other", other)));

        Assert.Contains(duplicate.Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task TheSimulatorLedger_RefusesAnAcceptedOperationWithoutAResult()
    {
        fixture.RequireAvailable();

        var refused = await Assert.ThrowsAsync<SqlException>(() => fixture.Database.ExecuteAsync(
            "INSERT INTO simulator.Operations (IdempotencyKey, Kind, Scenario, Amount, Currency, Accepted, ResultVisibleAt, CallCount, CreatedAt, UpdatedAt) "
            + "VALUES (@key, 'Charge', 'sim-approve', 1, 'EUR', 1, SYSUTCDATETIME(), 1, SYSUTCDATETIME(), SYSUTCDATETIME())",
            ("@key", $"charge-{Guid.NewGuid():D}")));

        Assert.Equal(547, refused.Number);
    }

    [Fact]
    public async Task Down_RefusesToDiscardPayments()
    {
        fixture.RequireAvailable();
        await fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer()));
        await using var context = fixture.Database.CreateContext();

        var refused = await Assert.ThrowsAsync<SqlException>(() => context.GetService<IMigrator>().MigrateAsync("0", TestContext.Current.CancellationToken));

        Assert.Equal(InitialPaymentSchema.PaymentDataExistsError, refused.Number);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheMigrations_RollBackAndReapply_OnAnEmptyDatabase()
    {
        fixture.RequireAvailable();
        await using var empty = new SqlServerTestDatabase();
        await empty.InitializeAsync();
        await using var context = empty.CreateContext();
        var migrator = context.GetService<IMigrator>();

        await migrator.MigrateAsync("0", TestContext.Current.CancellationToken);
        Assert.Equal(0, await empty.ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name IN ('Payments', 'Operations')"));
        await migrator.MigrateAsync(null, TestContext.Current.CancellationToken);

        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await empty.ScalarAsync<int>("SELECT COUNT(*) FROM sys.schemas WHERE name = 'simulator'"));
    }
}

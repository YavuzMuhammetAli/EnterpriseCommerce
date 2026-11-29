using EnterpriseCommerce.Order.Infrastructure.Persistence;
using EnterpriseCommerce.Order.Infrastructure.Persistence.Migrations;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EnterpriseCommerce.Order.IntegrationTests.Persistence;

/// <summary>
/// The migration on a real SQL Server (ADR-031): from an empty database to the designed schema, with the invariants as
/// database constraints, and a rollback that never discards orders or unpublished events.
/// </summary>
public sealed class MigrationTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private static readonly string[] Tables =
        ["Orders", "OrderLines", "OrderStatusChanges", "OrderReservations", "OrderReservationLines", "CheckoutSagas", "CheckoutSagaAttempts", "OrderPayments", "OutboxMessages", "ProcessedEvents"];

    [Fact]
    public async Task FromAnEmptyDatabase_TheMigrationAppliesTheModel_WithNoPendingChanges()
    {
        database.RequireAvailable();
        await using var context = database.CreateContext();

        var applied = await context.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["InitialOrderSchema", "InboxProcessedEvents", "PaymentAndConfirmation"], applied.Select(name => name[(name.IndexOf('_') + 1)..]));
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task TheSchema_HasEveryDesignedConstraintIndexAndTrigger()
    {
        database.RequireAvailable();

        var checks = await database.ScalarAsync<string>("SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY name) FROM sys.check_constraints");
        Assert.Equal(
            "CK_CheckoutSagaAttempts_Result,CK_CheckoutSagas_Attempts,CK_CheckoutSagas_CartCompletion,CK_CheckoutSagas_Completed,CK_CheckoutSagas_State,CK_CheckoutSagas_StuckInState,"
            + "CK_OrderLines_Currency,CK_OrderLines_LineNumber,CK_OrderLines_LineTotal,CK_OrderLines_Name,CK_OrderLines_Quantity,CK_OrderLines_Sku,CK_OrderLines_UnitPrice,"
            + "CK_OrderPayments_Accepted,CK_OrderPayments_PaymentMethod,CK_OrderPayments_State,"
            + "CK_OrderReservationLines_Quantity,CK_OrderReservations_Lifetime,CK_OrderReservations_Recorded,CK_OrderReservations_Status,"
            + "CK_Orders_CartVersion,CK_Orders_ClosedReason,CK_Orders_Currency,CK_Orders_CustomerSubject,CK_Orders_FailedHasReason,CK_Orders_FailureReason,CK_Orders_Fingerprint,"
            + "CK_Orders_LineCount,CK_Orders_OrderNumber,CK_Orders_ReasonMatchesStatus,CK_Orders_Status,CK_Orders_Totals,CK_Orders_Version,"
            + "CK_OrderStatusChanges_Status,CK_OutboxMessages_Attempts,CK_OutboxMessages_EnvelopeSize,CK_OutboxMessages_EventVersion,CK_ProcessedEvents_EventVersion",
            checks);

        var unique = await database.ScalarAsync<string>("SELECT STRING_AGG(i.name, ',') WITHIN GROUP (ORDER BY i.name) FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id WHERE t.is_ms_shipped = 0 AND i.is_unique = 1 AND i.is_primary_key = 0");
        Assert.Equal(
            $"{OrderDbContext.LineNumberIndex},{OrderDbContext.LineVariantIndex},{OrderDbContext.PaymentIdIndex},{OrderDbContext.CartClaimIndex},{OrderDbContext.IdempotencyIndex},{OrderDbContext.OrderNumberIndex},UX_OutboxMessages_EventId_EventVersion",
            unique);

        Assert.Equal(
            "([CartClaimActive]=(1))",
            await database.ScalarAsync<string>($"SELECT filter_definition FROM sys.indexes WHERE name = '{OrderDbContext.CartClaimIndex}'"));
        Assert.Equal(
            "([DueAt] IS NOT NULL)",
            await database.ScalarAsync<string>($"SELECT filter_definition FROM sys.indexes WHERE name = '{OrderDbContext.SagaDueIndex}'"));

        Assert.Equal(
            $"{OrderDbContext.LinesImmutableTrigger},{OrderDbContext.HistoryAppendOnlyTrigger}",
            await database.ScalarAsync<string>("SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY name) FROM sys.triggers"));
        Assert.Equal(1, await database.ScalarAsync<int>($"SELECT COUNT(*) FROM sys.sequences WHERE name = '{OrderDbContext.OrderNumberSequence}'"));

        // No foreign key leaves the service's own tables (database per service, ADR-003).
        Assert.Equal(
            "CheckoutSagas,OrderReservations,Orders",
            await database.ScalarAsync<string>("SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY name) FROM (SELECT DISTINCT OBJECT_NAME(referenced_object_id) AS name FROM sys.foreign_keys) AS referenced"));
    }

    [Fact]
    public async Task OrderLinesAndTheirHistory_CannotBeRewritten()
    {
        database.RequireAvailable();
        var orderId = await OrderSeed.PlaceAsync(database.Gate(), $"customer-{Guid.NewGuid():N}");

        var update = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync($"UPDATE OrderLines SET UnitPrice = 0.01 WHERE OrderId = '{orderId}'"));
        var delete = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync($"DELETE FROM OrderStatusChanges WHERE OrderId = '{orderId}'"));

        Assert.Equal((50201, 50202), (update.Number, delete.Number));
        Assert.Equal(19.99m, await database.ScalarAsync<decimal>($"SELECT MAX(UnitPrice) FROM OrderLines WHERE OrderId = '{orderId}'"));
    }

    [Fact]
    public async Task TheConstraints_RefuseWhatTheDomainRefuses()
    {
        database.RequireAvailable();
        var orderId = await OrderSeed.PlaceAsync(database.Gate(), $"customer-{Guid.NewGuid():N}");

        foreach (var statement in new[]
        {
            $"UPDATE Orders SET Total = Subtotal + 1 WHERE Id = '{orderId}'",
            $"UPDATE Orders SET Currency = 'JPY' WHERE Id = '{orderId}'",
            $"UPDATE Orders SET Status = 'Shipped' WHERE Id = '{orderId}'",
            $"UPDATE Orders SET FailureReason = 'PaymentDeclined' WHERE Id = '{orderId}'",
            $"UPDATE Orders SET Status = 'CheckoutFailed' WHERE Id = '{orderId}'",
            $"UPDATE Orders SET ClosedReason = 'CustomerRequested' WHERE Id = '{orderId}'",
            $"UPDATE CheckoutSagas SET State = 'Completed' WHERE OrderId = '{orderId}'",
        })
        {
            var failure = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(statement));
            Assert.Equal(SqlServerErrors.CheckConstraintViolation, failure.Number);
        }
    }

    [Fact]
    public async Task RollingBack_AnEmptyDatabase_RemovesTheSchema_AndTheMigrationRestoresIt()
    {
        await using var empty = new SqlServerTestDatabase();
        await empty.InitializeAsync();
        empty.RequireAvailable();
        await using var context = empty.CreateContext();
        var migrator = context.GetService<IMigrator>();
        var tableList = string.Join(", ", Tables.Select(table => $"'{table}'"));

        await migrator.MigrateAsync(Migration.InitialDatabase, TestContext.Current.CancellationToken);
        Assert.Equal(0, await empty.ScalarAsync<int>($"SELECT COUNT(*) FROM sys.tables WHERE name IN ({tableList})"));

        await migrator.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Tables.Length, await empty.ScalarAsync<int>($"SELECT COUNT(*) FROM sys.tables WHERE name IN ({tableList})"));
    }

    [Fact]
    public async Task RollingBack_ADatabaseWithProcessedEvents_IsRefused_AndKeepsTheRecords()
    {
        await using var consumed = new SqlServerTestDatabase();
        await consumed.InitializeAsync();
        consumed.RequireAvailable();
        await consumed.ExecuteAsync("INSERT INTO ProcessedEvents (Consumer, EventId, EventType, EventVersion, ProcessedAt) VALUES ('order.inventory-reservations', NEWID(), 'ReservationExpired', 1, SYSUTCDATETIME())");
        await using var context = consumed.CreateContext();

        var failure = await Assert.ThrowsAsync<SqlException>(() => context.GetService<IMigrator>().MigrateAsync("InitialOrderSchema", TestContext.Current.CancellationToken));

        Assert.Equal(InboxProcessedEvents.ProcessedEventsExistError, failure.Number);
        Assert.Equal(1, await consumed.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents"));
    }

    [Fact]
    public async Task RollingBack_ADatabaseWithOrders_IsRefused_AndKeepsEverything()
    {
        await using var withOrders = new SqlServerTestDatabase();
        await withOrders.InitializeAsync();
        withOrders.RequireAvailable();
        await OrderSeed.PlaceAsync(withOrders.Gate(), "customer-rollback");
        await using var context = withOrders.CreateContext();

        var failure = await Assert.ThrowsAsync<SqlException>(() => context.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase, TestContext.Current.CancellationToken));

        Assert.Equal(InitialOrderSchema.OrderDataExistsError, failure.Number);
        Assert.Equal((1, 2, 1), (
            await withOrders.ScalarAsync<int>("SELECT COUNT(*) FROM Orders"),
            await withOrders.ScalarAsync<int>("SELECT COUNT(*) FROM OrderLines"),
            await withOrders.ScalarAsync<int>("SELECT COUNT(*) FROM CheckoutSagas")));
    }
}

using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.IntegrationTests.Persistence;

/// <summary>
/// Staging inside a consumer's transaction (ADR-044 section 6): the store works on the context it is given, never opens a
/// transaction or saves, and a duplicate key is a no-op.
/// </summary>
public sealed class NotificationStagingStoreTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    [Fact]
    public async Task ADuplicateKey_IsANoOp_InTheDatabaseAndWithinTheSameContext()
    {
        database.RequireAvailable();
        var now = await Seed.DatabaseNowAsync(database);
        var existing = Seed.Customer(now);
        await Seed.InsertAsync(database, existing);
        var sameKeyElsewhere = Seed.Customer(now, orderId: existing.OrderId);
        var fresh = Seed.Customer(now);

        await using var context = database.CreateContext();
        var store = new NotificationStagingStore(context);

        Assert.False(await store.TryAddAsync(sameKeyElsewhere, TestContext.Current.CancellationToken));
        Assert.True(await store.TryAddAsync(fresh, TestContext.Current.CancellationToken));
        Assert.False(await store.TryAddAsync(Seed.Customer(now, orderId: fresh.OrderId), TestContext.Current.CancellationToken));

        // Nothing is written until the caller saves.
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Id = @id", ("@id", fresh.Id)));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Id = @id", ("@id", fresh.Id)));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Id = @id", ("@id", sameKeyElsewhere.Id)));
    }

    [Fact]
    public async Task InsideTheCallersTransaction_TheRowsCommitOrRollBackWithIt()
    {
        database.RequireAvailable();
        var now = await Seed.DatabaseNowAsync(database);
        var rolledBack = Seed.Customer(now);
        var committed = Seed.Customer(now);

        await using (var context = database.CreateContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            Assert.True(await new NotificationStagingStore(context).TryAddAsync(rolledBack, TestContext.Current.CancellationToken));
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        await using (var context = database.CreateContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            Assert.True(await new NotificationStagingStore(context).TryAddAsync(committed, TestContext.Current.CancellationToken));
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Id = @id", ("@id", rolledBack.Id)));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Id = @id", ("@id", committed.Id)));
    }

    [Fact]
    public async Task TwoConsumers_StagingTheSameKeyAtOnce_CreateOneRow()
    {
        database.RequireAvailable();
        var now = await Seed.DatabaseNowAsync(database);
        var orderId = Guid.CreateVersion7();

        async Task<bool> StageAsync()
        {
            await using var context = database.CreateContext();
            await using var transaction = await context.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var added = await new NotificationStagingStore(context).TryAddAsync(Seed.Customer(now, orderId: orderId), TestContext.Current.CancellationToken);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
            return added;
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(StageAsync, TestContext.Current.CancellationToken)));

        Assert.Equal(1, results.Count(added => added));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE OrderId = @o", ("@o", orderId)));
    }

    [Fact]
    public async Task ASuppressedRecord_IsStagedAsItIs()
    {
        database.RequireAvailable();
        var now = await Seed.DatabaseNowAsync(database);
        var orderId = Guid.CreateVersion7();
        var suppressed = EnterpriseCommerce.Notification.Domain.Notifications.Notification.CreateSuppressed(
            Guid.CreateVersion7(), NotificationKind.OrderExpired, IdempotencyKeys.Customer(NotificationKind.OrderExpired, orderId),
            new NotificationOrigin(Guid.CreateVersion7(), "corr-1", "c"), Seed.TenantId, orderId, null, Seed.Data(NotificationKind.OrderExpired), "en", now, "stale-fact");

        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<EnterpriseCommerce.Notification.Application.Delivery.INotificationStagingStore>().TryAddAsync(suppressed, TestContext.Current.CancellationToken));
        await scope.ServiceProvider.GetRequiredService<NotificationDbContext>().SaveChangesAsync(TestContext.Current.CancellationToken);

        var row = await Rows.NotificationAsync(database, suppressed.Id);
        Assert.Equal((NotificationStatus.Suppressed, "stale-fact", null), (row.Status, row.LastErrorCode, row.NextAttemptAt));
    }
}

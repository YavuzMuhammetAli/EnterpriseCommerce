using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.IntegrationTests.Processing;

/// <summary>
/// A notification that waited for an operator past its maximum age cannot be requeued, so the sweep closes it
/// (ADR-040 section 3): the SQL mirrors <c>Notification.ExpireIntervention</c>.
/// </summary>
public sealed class InterventionExpiryTests : IAsyncLifetime
{
    private readonly SqlServerTestDatabase database = new();

    public ValueTask InitializeAsync() => database.InitializeAsync();

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private async Task<NotificationAggregate> NeedingAnOperatorAsync(bool security, bool expired)
    {
        var now = await Seed.DatabaseNowAsync(database);
        var notification = security ? Seed.Security(now.AddMinutes(-10)) : Seed.Customer(now.AddMinutes(-10));
        notification.Claim("w", now.AddMinutes(1), now.AddMinutes(-10), Seed.Policy, Seed.NoJitter);
        notification.RequireIntervention("w", "template-error", now.AddMinutes(-9));
        await Seed.InsertAsync(database, notification);
        if (security)
        {
            await Seed.InsertContentAsync(database, notification);
        }

        if (expired)
        {
            await database.ExecuteAsync("UPDATE Notifications SET ExpiresAt = DATEADD(second, -30, SYSDATETIMEOFFSET()) WHERE Id = @id", ("@id", notification.Id));
        }

        return notification;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExpiredIntervention_IsClosedAsFailed_AndItsContentIsDeleted(bool security)
    {
        database.RequireAvailable();
        var notification = await NeedingAnOperatorAsync(security, expired: true);
        await using var harness = StoreHarness.Create(database);

        var closed = await harness.Singleton<DeliveryClaimStore>().ExpireInterventionsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, closed);
        var row = await Rows.NotificationAsync(database, notification.Id);
        Assert.Equal((NotificationStatus.Failed, "intervention-expired", null, null), (row.Status, row.LastErrorCode, row.NextAttemptAt, row.LeaseOwner));
        Assert.NotNull(row.CompletedAt);
        Assert.False(await Rows.HasContentAsync(database, notification.Id));

        // A second sweep finds nothing, and the closed row can never be requeued.
        Assert.Equal(0, await harness.Singleton<DeliveryClaimStore>().ExpireInterventionsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await database.ScalarAsync<int>(OperatorRunbook.RequeueSql, ("@id", notification.Id), ("@operator", "alice")));
    }

    [Fact]
    public async Task AnInterventionWithinItsMaximumAge_IsLeftAlone_WithItsContent()
    {
        database.RequireAvailable();
        var notification = await NeedingAnOperatorAsync(security: true, expired: false);
        await using var harness = StoreHarness.Create(database);

        Assert.Equal(0, await harness.Singleton<DeliveryClaimStore>().ExpireInterventionsAsync(TestContext.Current.CancellationToken));

        var row = await Rows.NotificationAsync(database, notification.Id);
        Assert.Equal((NotificationStatus.RequiresIntervention, "template-error"), (row.Status, row.LastErrorCode));
        Assert.True(await Rows.HasContentAsync(database, notification.Id));
    }

    [Fact]
    public async Task OnlyInterventionsAreClosed_AnExpiredPendingRowIsNotTouchedBySweep()
    {
        database.RequireAvailable();
        var now = await Seed.DatabaseNowAsync(database);
        var pending = Seed.Customer(now.AddMinutes(-10));
        await Seed.InsertAsync(database, pending);
        await database.ExecuteAsync("UPDATE Notifications SET ExpiresAt = DATEADD(second, -30, SYSDATETIMEOFFSET()) WHERE Id = @id", ("@id", pending.Id));
        await using var harness = StoreHarness.Create(database);

        Assert.Equal(0, await harness.Singleton<DeliveryClaimStore>().ExpireInterventionsAsync(TestContext.Current.CancellationToken));

        Assert.Equal(NotificationStatus.Pending, (await Rows.NotificationAsync(database, pending.Id)).Status);
    }
}

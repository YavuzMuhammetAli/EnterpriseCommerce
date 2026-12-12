using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.IntegrationTests.Processing;

/// <summary>The claim: SQL Server's clock decides what is due, READPAST keeps claimers apart, and a recovered lease goes through the domain (ADR-040 section 4).</summary>
public sealed class DeliveryClaimStoreTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    // The attempts are append-only: the trigger is switched off for the test cleanup only.
    private async Task ResetAsync() => await database.ExecuteAsync(
        "DISABLE TRIGGER TR_DeliveryAttempts_AppendOnly ON DeliveryAttempts; DELETE FROM DeliveryAttempts; ENABLE TRIGGER TR_DeliveryAttempts_AppendOnly ON DeliveryAttempts;"
        + " DELETE FROM ProtectedContents; DELETE FROM Notifications;");

    [Fact]
    public async Task OnlyDueNotifications_AreClaimed_AndTheyBecomeProcessingUnderAFreshLease()
    {
        database.RequireAvailable();
        await ResetAsync();
        var now = await Seed.DatabaseNowAsync(database);
        var due = Seed.Customer(now.AddSeconds(-5));
        var future = Seed.Customer(now.AddMinutes(10));
        var retryDue = Seed.Customer(now.AddMinutes(-3));
        retryDue.Claim("old", now.AddMinutes(-2), now.AddMinutes(-3), Seed.Policy, Seed.NoJitter);
        retryDue.DeferForResolution("old", "order-unavailable", now.AddMinutes(-3), Seed.Policy, Seed.NoJitter);
        var finished = Seed.Customer(now.AddMinutes(-5));
        finished.Claim("old", now.AddMinutes(-4), now.AddMinutes(-5), Seed.Policy, Seed.NoJitter);
        finished.Suppress("old", "policy", now.AddMinutes(-5));
        var held = Seed.Customer(now.AddMinutes(-5));
        held.Claim("other", now.AddMinutes(5), now.AddMinutes(-5), Seed.Policy, Seed.NoJitter);
        await Seed.InsertAsync(database, due, future, retryDue, finished, held);
        await using var harness = StoreHarness.Create(database);

        var claimed = await harness.Singleton<DeliveryClaimStore>().ClaimAsync(20, Lease, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { due.Id, retryDue.Id }.Order(), claimed.Select(c => c.NotificationId).Order());
        var owner = Assert.Single(claimed.Select(c => c.LeaseOwner).Distinct());
        foreach (var id in new[] { due.Id, retryDue.Id })
        {
            var row = await Rows.NotificationAsync(database, id);
            Assert.Equal((NotificationStatus.Processing, owner), (row.Status, row.LeaseOwner));
            Assert.InRange(row.LeaseUntil!.Value - await Seed.DatabaseNowAsync(database), TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(61));
        }

        Assert.Equal(NotificationStatus.Pending, (await Rows.NotificationAsync(database, future.Id)).Status);
        Assert.Equal("other", (await Rows.NotificationAsync(database, held.Id)).LeaseOwner);

        // Nothing is left due: a second claim finds nothing.
        Assert.Empty(await harness.Singleton<DeliveryClaimStore>().ClaimAsync(20, Lease, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheBatchSize_BoundsTheClaim_OldestDueFirst()
    {
        database.RequireAvailable();
        await ResetAsync();
        var now = await Seed.DatabaseNowAsync(database);
        var notifications = Enumerable.Range(1, 10).Select(i => Seed.Customer(now.AddMinutes(-i))).ToList();
        await Seed.InsertAsync(database, [.. notifications]);
        await using var harness = StoreHarness.Create(database);

        var claimed = await harness.Singleton<DeliveryClaimStore>().ClaimAsync(3, Lease, TestContext.Current.CancellationToken);

        Assert.Equal(notifications.TakeLast(3).Select(n => n.Id).Order(), claimed.Select(c => c.NotificationId).Order());
    }

    [Fact]
    public async Task ConcurrentClaimers_NeverClaimTheSameNotification()
    {
        database.RequireAvailable();
        await ResetAsync();
        var now = await Seed.DatabaseNowAsync(database);
        var notifications = Enumerable.Range(1, 300).Select(i => Seed.Customer(now.AddSeconds(-i))).ToArray();
        await Seed.InsertAsync(database, notifications);
        await using var harness = StoreHarness.Create(database);
        var store = harness.Singleton<DeliveryClaimStore>();

        // Eight claimers, each looping until nothing is due, all at once.
        var sets = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            var mine = new List<Guid>();
            while (await store.ClaimAsync(11, Lease, TestContext.Current.CancellationToken) is { Count: > 0 } batch)
            {
                mine.AddRange(batch.Select(c => c.NotificationId));
            }

            return mine;
        }, TestContext.Current.CancellationToken)));

        var all = sets.SelectMany(set => set).ToList();
        Assert.Equal(300, all.Count);
        Assert.Equal(300, all.Distinct().Count());
        Assert.Equal(notifications.Select(n => n.Id).Order(), all.Order());
        Assert.Equal(300, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Status = 'Processing'"));
    }

    [Fact]
    public async Task AnExpiredLease_IsRecovered_AndAnInFlightAttemptBecomesAmbiguous_Persisted()
    {
        database.RequireAvailable();
        await ResetAsync();
        var now = await Seed.DatabaseNowAsync(database);

        // A worker claimed it, wrote the in-flight attempt, and died: its lease ended a minute ago.
        var crashed = Seed.Customer(now.AddMinutes(-10));
        crashed.Claim("dead-worker", now.AddMinutes(-1), now.AddMinutes(-2), Seed.Policy, Seed.NoJitter);
        crashed.StartAttempt("dead-worker", now.AddMinutes(-2), Seed.Policy);

        // One that died before it sent anything: no attempt.
        var idle = Seed.Customer(now.AddMinutes(-10));
        idle.Claim("dead-worker", now.AddMinutes(-1), now.AddMinutes(-2), Seed.Policy, Seed.NoJitter);
        await Seed.InsertAsync(database, crashed, idle);
        await using var harness = StoreHarness.Create(database);

        var claimed = await harness.Singleton<DeliveryClaimStore>().ClaimAsync(20, Lease, TestContext.Current.CancellationToken);

        // Only the one with nothing in flight is handed to a processor; the other was resolved by the domain at once.
        var mine = Assert.Single(claimed);
        Assert.Equal(idle.Id, mine.NotificationId);
        Assert.Equal(mine.LeaseOwner, (await Rows.NotificationAsync(database, idle.Id)).LeaseOwner);

        var row = await Rows.NotificationAsync(database, crashed.Id);
        Assert.Equal((NotificationStatus.RetryScheduled, "ambiguous", null, 1), (row.Status, row.LastErrorCode, row.LeaseOwner, row.Deferrals));
        Assert.True(row.NextAttemptAt > await Seed.DatabaseNowAsync(database));
        var attempt = Assert.Single(await Rows.AttemptsAsync(database, crashed.Id));
        Assert.Equal((AttemptOutcome.Ambiguous, "lease-expired"), (attempt.Outcome, attempt.ErrorCode));
        Assert.NotNull(attempt.CompletedAt);
    }

    [Fact]
    public async Task ASecondAmbiguousOutcome_AfterARestart_NeedsAnOperator()
    {
        database.RequireAvailable();
        await ResetAsync();
        var now = await Seed.DatabaseNowAsync(database);

        // The first attempt was already ambiguous and was retried; the retry's worker crashed with its attempt in flight.
        var notification = Seed.Customer(now.AddMinutes(-30));
        notification.Claim("w1", now.AddMinutes(-28), now.AddMinutes(-30), Seed.Policy, Seed.NoJitter);
        notification.StartAttempt("w1", now.AddMinutes(-30), Seed.Policy);
        notification.RecordOutcome("w1", new AttemptResult(AttemptOutcome.Ambiguous, "smtp-timeout", null, 30000), now.AddMinutes(-29), Seed.Policy, Seed.NoJitter);
        notification.Claim("w2", now.AddMinutes(-1), now.AddMinutes(-20), Seed.Policy, Seed.NoJitter);
        notification.StartAttempt("w2", now.AddMinutes(-20), Seed.Policy);
        await Seed.InsertAsync(database, notification);
        await using var harness = StoreHarness.Create(database);

        Assert.Empty(await harness.Singleton<DeliveryClaimStore>().ClaimAsync(20, Lease, TestContext.Current.CancellationToken));

        var row = await Rows.NotificationAsync(database, notification.Id);
        Assert.Equal((NotificationStatus.RequiresIntervention, "ambiguous-twice", null, null), (row.Status, row.LastErrorCode, row.LeaseOwner, row.NextAttemptAt));
        Assert.Equal([AttemptOutcome.Ambiguous, AttemptOutcome.Ambiguous], (await Rows.AttemptsAsync(database, notification.Id)).Select(a => a.Outcome));
        var backlog = await harness.Singleton<DeliveryClaimStore>().CountAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, backlog.RequiresIntervention);
    }

    [Fact]
    public async Task TheBacklog_CountsPendingOldestDueAndInterventions()
    {
        database.RequireAvailable();
        await ResetAsync();
        var now = await Seed.DatabaseNowAsync(database);
        var overdue = Seed.Customer(now.AddMinutes(-4));
        var fresh = Seed.Customer(now.AddSeconds(-1));
        var later = Seed.Customer(now.AddHours(1));
        var stuck = Seed.Customer(now.AddMinutes(-9));
        stuck.Claim("w", now.AddMinutes(1), now.AddMinutes(-9), Seed.Policy, Seed.NoJitter);
        stuck.RequireIntervention("w", "template-error", now.AddMinutes(-8));
        await Seed.InsertAsync(database, overdue, fresh, later, stuck);
        await using var harness = StoreHarness.Create(database);

        var backlog = await harness.Singleton<DeliveryClaimStore>().CountAsync(TestContext.Current.CancellationToken);

        Assert.Equal((3, 1), (backlog.Pending, backlog.RequiresIntervention));
        Assert.InRange(backlog.OldestPendingAgeSeconds, 235, 250);
    }

    [Fact]
    public async Task TheSweep_DeletesOnlyContentPastItsExpiry()
    {
        database.RequireAvailable();
        await ResetAsync();
        var now = await Seed.DatabaseNowAsync(database);
        var expired = Seed.Security(now.AddHours(-2), now.AddMinutes(-1));
        var live = Seed.Security(now);
        await Seed.InsertAsync(database, expired, live);
        await Seed.InsertContentAsync(database, expired);
        await Seed.InsertContentAsync(database, live);
        await using var harness = StoreHarness.Create(database);

        Assert.Equal(1, await harness.Singleton<DeliveryClaimStore>().SweepContentAsync(TestContext.Current.CancellationToken));

        Assert.False(await Rows.HasContentAsync(database, expired.Id));
        Assert.True(await Rows.HasContentAsync(database, live.Id));

        // The notification itself is not touched by the sweep: its next attempt fails it (the maximum age has passed).
        Assert.Equal(NotificationStatus.Pending, (await Rows.NotificationAsync(database, expired.Id)).Status);
    }
}

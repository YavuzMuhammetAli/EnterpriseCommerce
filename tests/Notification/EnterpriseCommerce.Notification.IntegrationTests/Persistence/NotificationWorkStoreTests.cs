using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.IntegrationTests.Persistence;

/// <summary>The work store: the conditional, lease-checked write of the delivery processor (ADR-040 section 4).</summary>
public sealed class NotificationWorkStoreTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private const string Owner = "worker-a";

    /// <summary>A notification claimed on the database's clock (lease two minutes), inserted as <c>Processing</c>.</summary>
    private async Task<NotificationAggregate> ClaimedAsync(Func<DateTimeOffset, NotificationAggregate>? build = null, bool startAttempt = false)
    {
        var now = await Seed.DatabaseNowAsync(database);
        var notification = (build ?? (at => Seed.Customer(at)))(now);
        notification.Claim(Owner, now.AddMinutes(2), now, Seed.Policy, Seed.NoJitter);
        if (startAttempt)
        {
            notification.StartAttempt(Owner, now, Seed.Policy);
        }

        await Seed.InsertAsync(database, notification);
        return notification;
    }

    private static T Resolve<T>(AsyncServiceScope scope)
        where T : notnull => scope.ServiceProvider.GetRequiredService<T>();

    [Fact]
    public async Task ANotification_RoundTrips_WithItsAttemptsAndData()
    {
        database.RequireAvailable();
        var notification = await ClaimedAsync(startAttempt: true);
        notification.AssignRecipientSubject(Owner, "customer-1");
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var store = Resolve<INotificationWorkStore>(scope);

        Assert.True(await store.SaveAsync(notification, Owner, [], TestContext.Current.CancellationToken));
        var loaded = await store.LoadAsync(notification.Id, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(notification.Kind, loaded.Kind);
        Assert.Equal(("customer-1", NotificationStatus.Processing, Owner, 1), (loaded.RecipientSubject, loaded.Status, loaded.LeaseOwner, loaded.Attempts));
        Assert.Equal(notification.TemplateData.Values, loaded.TemplateData.Values);
        Assert.Equal(notification.ExpiresAt, loaded.ExpiresAt);
        var attempt = Assert.Single(loaded.DeliveryAttempts);
        Assert.Equal((1, AttemptOutcome.InFlight), (attempt.Number, attempt.Outcome));
        Assert.Null(await store.LoadAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnAcceptedSend_IsPersisted_AndTheContentOfASecurityEmailGoesInTheSameTransaction()
    {
        database.RequireAvailable();
        var notification = await ClaimedAsync(now => Seed.Security(now), startAttempt: true);
        await Seed.InsertContentAsync(database, notification);
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var store = Resolve<INotificationWorkStore>(scope);
        Assert.NotNull(await store.GetProtectedContentAsync(notification.Id, TestContext.Current.CancellationToken));

        var now = await Seed.DatabaseNowAsync(database);
        notification.RecordOutcome(Owner, new AttemptResult(AttemptOutcome.Accepted, null, "provider-1", 120), now, Seed.Policy, Seed.NoJitter);
        Assert.True(await store.SaveAsync(notification, Owner, [], TestContext.Current.CancellationToken));

        var row = await Rows.NotificationAsync(database, notification.Id);
        Assert.Equal((NotificationStatus.Sent, "provider-1", null), (row.Status, row.ProviderMessageId, row.LeaseOwner));
        Assert.NotNull(row.SentAt);
        var attempt = Assert.Single(await Rows.AttemptsAsync(database, notification.Id));
        Assert.Equal((AttemptOutcome.Accepted, 120), (attempt.Outcome, attempt.DurationMs));
        Assert.False(await Rows.HasContentAsync(database, notification.Id));
        Assert.Null(await store.GetProtectedContentAsync(notification.Id, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Suppressed")]
    [InlineData("RetryScheduled")]
    [InlineData("RequiresIntervention")]
    public async Task OnlyATerminalState_DeletesTheContent(string target)
    {
        database.RequireAvailable();
        var notification = await ClaimedAsync(now => Seed.Security(now));
        await Seed.InsertContentAsync(database, notification);
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var now = await Seed.DatabaseNowAsync(database);
        switch (target)
        {
            case "Failed": notification.Fail(Owner, "content-unavailable", now); break;
            case "Suppressed": notification.Suppress(Owner, "policy", now); break;
            case "RetryScheduled": notification.DeferForResolution(Owner, "address-unavailable", now, Seed.Policy, Seed.NoJitter); break;
            default: notification.RequireIntervention(Owner, "template-error", now); break;
        }

        Assert.True(await Resolve<INotificationWorkStore>(scope).SaveAsync(notification, Owner, [], TestContext.Current.CancellationToken));

        Assert.Equal(target, (await Rows.NotificationAsync(database, notification.Id)).Status.ToString());
        Assert.Equal(target is "Failed" or "Suppressed", !await Rows.HasContentAsync(database, notification.Id));
    }

    [Fact]
    public async Task ARetry_IsScheduledInTheFuture_OnTheDatabaseClock_AndTheHistoryOnlyGrows()
    {
        database.RequireAvailable();
        var notification = await ClaimedAsync(startAttempt: true);
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var store = Resolve<INotificationWorkStore>(scope);
        var now = await Seed.DatabaseNowAsync(database);

        notification.RecordOutcome(Owner, new AttemptResult(AttemptOutcome.Transient, "smtp-421", null, 80), now, Seed.Policy, Seed.NoJitter);
        Assert.True(await store.SaveAsync(notification, Owner, [], TestContext.Current.CancellationToken));

        var row = await Rows.NotificationAsync(database, notification.Id);
        Assert.Equal((NotificationStatus.RetryScheduled, "smtp-421", 1, null), (row.Status, row.LastErrorCode, row.Deferrals, row.LeaseOwner));
        Assert.InRange(row.NextAttemptAt!.Value - await Seed.DatabaseNowAsync(database), TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(31));
        var first = Assert.Single(await Rows.AttemptsAsync(database, notification.Id));

        // The next claim, attempt and result: the first attempt is untouched and a second one is appended.
        var later = now.AddMinutes(5);
        notification.Claim(Owner, later.AddMinutes(2), later, Seed.Policy, Seed.NoJitter);
        await database.ExecuteAsync("UPDATE Notifications SET Status = 'Processing', LeaseOwner = @o, LeaseUntil = DATEADD(minute, 2, SYSDATETIMEOFFSET()) WHERE Id = @id", ("@o", Owner), ("@id", notification.Id));
        notification.StartAttempt(Owner, later, Seed.Policy);
        notification.RecordOutcome(Owner, new AttemptResult(AttemptOutcome.Accepted, null, null, 10), later, Seed.Policy, Seed.NoJitter);
        Assert.True(await store.SaveAsync(notification, Owner, [], TestContext.Current.CancellationToken));

        var attempts = await Rows.AttemptsAsync(database, notification.Id);
        Assert.Equal([1, 2], attempts.Select(a => a.Number));
        Assert.Equal((first.StartedAt, first.CompletedAt, first.Outcome, first.ErrorCode), (attempts[0].StartedAt, attempts[0].CompletedAt, attempts[0].Outcome, attempts[0].ErrorCode));
        Assert.Equal(AttemptOutcome.Accepted, attempts[1].Outcome);
    }

    [Fact]
    public async Task ALostLease_WritesNothing_AndAnswersFalse()
    {
        database.RequireAvailable();
        var notification = await ClaimedAsync(startAttempt: true);
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var store = Resolve<INotificationWorkStore>(scope);
        var now = await Seed.DatabaseNowAsync(database);
        notification.RecordOutcome(Owner, new AttemptResult(AttemptOutcome.Accepted, null, null, 5), now, Seed.Policy, Seed.NoJitter);

        // Another owner holds the row.
        await database.ExecuteAsync("UPDATE Notifications SET LeaseOwner = 'worker-b' WHERE Id = @id", ("@id", notification.Id));
        Assert.False(await store.SaveAsync(notification, Owner, [], TestContext.Current.CancellationToken));
        await AssertUntouchedAsync(notification.Id, "Processing");

        // The right owner, but the lease expired on the database's clock.
        await database.ExecuteAsync("UPDATE Notifications SET LeaseOwner = @o, LeaseUntil = DATEADD(second, -1, SYSDATETIMEOFFSET()) WHERE Id = @id", ("@o", Owner), ("@id", notification.Id));
        Assert.False(await store.SaveAsync(notification, Owner, [], TestContext.Current.CancellationToken));
        await AssertUntouchedAsync(notification.Id, "Processing");

        // Not processing any more (an operator or another instance moved it on).
        await database.ExecuteAsync("UPDATE Notifications SET Status = 'RequiresIntervention', LeaseOwner = NULL, LeaseUntil = NULL, NextAttemptAt = NULL WHERE Id = @id", ("@id", notification.Id));
        Assert.False(await store.SaveAsync(notification, Owner, [], TestContext.Current.CancellationToken));
        await AssertUntouchedAsync(notification.Id, "RequiresIntervention");

        Assert.False(await store.SaveAsync(Seed.Customer(now), Owner, [], TestContext.Current.CancellationToken));
    }

    private async Task AssertUntouchedAsync(Guid id, string status)
    {
        Assert.Equal(status, (await Rows.NotificationAsync(database, id)).Status.ToString());
        Assert.Equal(AttemptOutcome.InFlight, Assert.Single(await Rows.AttemptsAsync(database, id)).Outcome);
    }

    [Fact]
    public async Task AFanOutParent_InsertsItsChildren_AndSkipsAKeyThatExists()
    {
        database.RequireAvailable();
        var parent = await ClaimedAsync(now => Seed.MerchantParent(now));
        var now = await Seed.DatabaseNowAsync(database);
        var existing = NotificationAggregate.CreateMerchantChild(parent, "owner-1", Guid.CreateVersion7(), now);
        await Seed.InsertAsync(database, existing);
        var duplicate = NotificationAggregate.CreateMerchantChild(parent, "owner-1", Guid.CreateVersion7(), now);
        var fresh = NotificationAggregate.CreateMerchantChild(parent, "admin-2", Guid.CreateVersion7(), now);
        parent.Suppress(Owner, "fanned-out", now);

        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        Assert.True(await Resolve<INotificationWorkStore>(scope).SaveAsync(parent, Owner, [duplicate, fresh], TestContext.Current.CancellationToken));

        Assert.Equal(NotificationStatus.Suppressed, (await Rows.NotificationAsync(database, parent.Id)).Status);
        Assert.Equal(3, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE OrderId = @o", ("@o", parent.OrderId!.Value)));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Id = @id", ("@id", fresh.Id)));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Id = @id", ("@id", duplicate.Id)));
        var child = await Rows.NotificationAsync(database, fresh.Id);
        Assert.Equal(("admin-2", NotificationStatus.Pending), (child.RecipientSubject, child.Status));
    }

    [Fact]
    public async Task AFailedSave_RollsBackTheContentDeletionToo()
    {
        database.RequireAvailable();
        var notification = await ClaimedAsync(now => Seed.Security(now), startAttempt: true);
        await Seed.InsertContentAsync(database, notification);
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var store = Resolve<INotificationWorkStore>(scope);
        var now = await Seed.DatabaseNowAsync(database);
        notification.RecordOutcome(Owner, new AttemptResult(AttemptOutcome.Permanent, "smtp-550", null, 30), now, Seed.Policy, Seed.NoJitter);

        // Another transaction holds the attempt row: the save deletes the content first, then cannot update the attempt.
        await using var blocker = new SqlConnection(database.ConnectionString);
        await blocker.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var hold = new SqlCommand("UPDATE DeliveryAttempts SET ErrorCode = ErrorCode WHERE NotificationId = @id", blocker, transaction))
        {
            hold.Parameters.AddWithValue("@id", notification.Id);
            await hold.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await Assert.ThrowsAsync<DataStoreUnavailableException>(() => store.SaveAsync(notification, Owner, [], TestContext.Current.CancellationToken));
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);

        Assert.True(await Rows.HasContentAsync(database, notification.Id));
        await AssertUntouchedAsync(notification.Id, "Processing");
    }
}

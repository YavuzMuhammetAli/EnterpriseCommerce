using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.IntegrationTests.Processing;

/// <summary>The runbook's requeue statement (ADR-040 section 3), run exactly as written.</summary>
public sealed class OperatorRequeueTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private async Task<Guid> InterventionAsync(int attempts = 3, int deferrals = 2)
    {
        var now = await Seed.DatabaseNowAsync(database);
        var notification = Seed.Customer(now.AddMinutes(-10));
        notification.Claim("w", now.AddMinutes(1), now.AddMinutes(-10), Seed.Policy, Seed.NoJitter);
        notification.RequireIntervention("w", "ambiguous-twice", now.AddMinutes(-9));
        await Seed.InsertAsync(database, notification);
        await database.ExecuteAsync("UPDATE Notifications SET Attempts = @a, Deferrals = @d WHERE Id = @id", ("@a", attempts), ("@d", deferrals), ("@id", notification.Id));
        return notification.Id;
    }

    private Task<int> RequeueAsync(Guid id, string operatorName = "alice") =>
        database.ScalarAsync<int>(OperatorRunbook.RequeueSql, ("@id", id), ("@operator", operatorName));

    [Fact]
    public async Task TheRequeue_StartsAFreshBudget_AndMakesTheNotificationDueNow()
    {
        database.RequireAvailable();
        var id = await InterventionAsync();

        Assert.Equal(1, await RequeueAsync(id));

        var row = await Rows.NotificationAsync(database, id);
        Assert.Equal((NotificationStatus.Pending, 3, 3, 0, "requeued-by-alice", null), (row.Status, row.Attempts, row.SendBudgetStart, row.Deferrals, row.LastErrorCode, row.LeaseOwner));
        Assert.True(row.NextAttemptAt <= await Seed.DatabaseNowAsync(database));

        // The domain reads the same row as a fresh budget: attempts so far no longer count.
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var loaded = await scope.ServiceProvider.GetRequiredService<INotificationWorkStore>().LoadAsync(id, TestContext.Current.CancellationToken);
        Assert.Equal((3, 0), (loaded!.Attempts, loaded.BudgetAttempts));
        Assert.True(Seed.Policy.HasSendAttemptsLeft(loaded.BudgetAttempts));

        // Idempotent: the second run finds nothing to requeue.
        Assert.Equal(0, await RequeueAsync(id));
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("RetryScheduled")]
    [InlineData("Sent")]
    [InlineData("Failed")]
    [InlineData("Suppressed")]
    public async Task OnlyANotificationThatNeedsAnOperator_IsRequeued(string status)
    {
        database.RequireAvailable();
        var id = await InterventionAsync();
        var completed = status is "Sent" or "Failed" or "Suppressed";
        await database.ExecuteAsync(
            "UPDATE Notifications SET Status = @s, NextAttemptAt = CASE WHEN @s IN ('Pending', 'RetryScheduled') THEN SYSDATETIMEOFFSET() END,"
            + " SentAt = CASE WHEN @s = 'Sent' THEN SYSDATETIMEOFFSET() END, CompletedAt = CASE WHEN @c = 1 THEN SYSDATETIMEOFFSET() END WHERE Id = @id",
            ("@s", status), ("@c", completed ? 1 : 0), ("@id", id));

        Assert.Equal(0, await RequeueAsync(id));

        var row = await Rows.NotificationAsync(database, id);
        Assert.Equal((status, 0, "ambiguous-twice"), (row.Status.ToString(), row.SendBudgetStart, row.LastErrorCode));
    }

    [Fact]
    public async Task ANotificationPastItsMaximumAge_IsNeverRequeued()
    {
        database.RequireAvailable();
        var id = await InterventionAsync();
        await database.ExecuteAsync("UPDATE Notifications SET ExpiresAt = DATEADD(second, -1, SYSDATETIMEOFFSET()) WHERE Id = @id", ("@id", id));

        Assert.Equal(0, await RequeueAsync(id));

        Assert.Equal(NotificationStatus.RequiresIntervention, (await Rows.NotificationAsync(database, id)).Status);
    }

    [Theory]
    [InlineData("Alice")]
    [InlineData("a b")]
    [InlineData("alice;drop")]
    public async Task AnOperatorThatIsNotAToken_ChangesNothing(string operatorName)
    {
        database.RequireAvailable();
        var id = await InterventionAsync();

        var error = await Assert.ThrowsAsync<SqlException>(() => RequeueAsync(id, operatorName));

        Assert.Contains("CK_Notifications_LastErrorCode", error.Message, StringComparison.Ordinal);
        Assert.Equal(NotificationStatus.RequiresIntervention, (await Rows.NotificationAsync(database, id)).Status);
    }

    [Fact]
    public async Task TheInterventionList_ShowsTheOldestFirst_WithoutAnyPersonalData()
    {
        database.RequireAvailable();
        var id = await InterventionAsync();

        var rows = await database.RowsAsync(OperatorRunbook.InterventionListSql);

        Assert.Contains(rows, row => (Guid)row["Id"]! == id);
        Assert.Equal(["Id", "Kind", "LastErrorCode", "Attempts", "CreatedAt", "ExpiresAt"], rows[0].Keys);
    }
}

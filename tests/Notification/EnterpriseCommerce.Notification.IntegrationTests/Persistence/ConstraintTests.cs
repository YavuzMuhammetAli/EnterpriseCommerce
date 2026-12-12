using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace EnterpriseCommerce.Notification.IntegrationTests.Persistence;

/// <summary>Every database constraint of the schema, exercised with raw SQL so no domain rule can stand in for it.</summary>
public sealed class ConstraintTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    // A valid pending customer row. Each case below changes one column.
    private const string InsertSql = """
        INSERT INTO Notifications (Id, Kind, Category, RecipientRole, IdempotencyKey, TemplateData, TemplateVersion, Culture, Status, Attempts, SendBudgetStart, Deferrals,
            NextAttemptAt, LeaseOwner, LeaseUntil, ExpiresAt, LastErrorCode, CreatedAt, SentAt, TenantId, OrderId, RecipientSubject)
        VALUES (@id, @kind, @category, @role, @key, '{}', 1, 'en', @status, @attempts, @budget, @deferrals,
            SYSDATETIMEOFFSET(), @owner, @until, DATEADD(hour, 24, SYSDATETIMEOFFSET()), @code, SYSDATETIMEOFFSET(), @sentAt, @tenant, @order, @subject)
        """;

    private static (string, object)[] Valid(string? key = null) =>
    [
        ("@id", Guid.CreateVersion7()), ("@kind", "order-confirmed"), ("@category", "OrderUpdates"), ("@role", "Customer"),
        ("@key", key ?? $"k-{Guid.NewGuid():N}"), ("@status", "Pending"), ("@attempts", 0), ("@budget", 0), ("@deferrals", 0),
        ("@owner", DBNull.Value), ("@until", DBNull.Value), ("@code", DBNull.Value), ("@sentAt", DBNull.Value),
        ("@tenant", Guid.NewGuid()), ("@order", Guid.NewGuid()), ("@subject", DBNull.Value),
    ];

    private static (string, object)[] With(string name, object value, params (string, object)[] more)
    {
        var parameters = Valid().Where(p => p.Item1 != name && more.All(m => m.Item1 != p.Item1)).Append((name, value)).Concat(more);
        return [.. parameters];
    }

    [Fact]
    public async Task AValidRow_Inserts()
    {
        database.RequireAvailable();
        await database.ExecuteAsync(InsertSql, Valid());
    }

    [Fact]
    public async Task TheIdempotencyKey_IsUnique_AndCaseSensitive()
    {
        database.RequireAvailable();
        await database.ExecuteAsync(InsertSql, Valid("order-confirmed:AbC"));

        var duplicate = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(InsertSql, Valid("order-confirmed:AbC")));
        Assert.Equal(2601, duplicate.Number);

        // A key that differs only by case is another key: keys carry subjects, and subjects are case-sensitive.
        await database.ExecuteAsync(InsertSql, Valid("order-confirmed:abc"));
    }

    public static TheoryData<string, string, object> BadValues() => new()
    {
        { "CK_Notifications_Status", "@status", "Delivered" },
        { "CK_Notifications_Kind", "@kind", "newsletter" },
        { "CK_Notifications_Category", "@category", "Marketing" },
        { "CK_Notifications_RecipientRole", "@role", "Admin" },
        { "CK_Notifications_Attempts|CK_Notifications_SendBudgetStart", "@attempts", -1 },
        { "CK_Notifications_Deferrals", "@deferrals", -1 },
        { "CK_Notifications_LastErrorCode", "@code", "Has Space" },
    };

    [Theory]
    [MemberData(nameof(BadValues))]
    public async Task ABadValue_IsRefusedByItsCheck(string constraint, string parameter, object value)
    {
        database.RequireAvailable();
        var error = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(InsertSql, With(parameter, value)));

        Assert.Equal(547, error.Number);
        Assert.Contains(constraint.Split('|'), name => error.Message.Contains(name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSendBudgetStart_IsBetweenZeroAndTheAttempts()
    {
        database.RequireAvailable();
        var error = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(InsertSql, With("@budget", 3, ("@attempts", 2))));
        Assert.Contains("CK_Notifications_SendBudgetStart", error.Message, StringComparison.Ordinal);

        await database.ExecuteAsync(InsertSql, With("@budget", 2, ("@attempts", 2)));
    }

    [Fact]
    public async Task ALease_ExistsExactlyWhileProcessing()
    {
        database.RequireAvailable();
        var processingWithoutLease = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(InsertSql, With("@status", "Processing")));
        Assert.Contains("CK_Notifications_Lease", processingWithoutLease.Message, StringComparison.Ordinal);

        var pendingWithLease = await Assert.ThrowsAsync<SqlException>(
            () => database.ExecuteAsync(InsertSql, With("@owner", "worker-a", ("@until", DateTimeOffset.UtcNow.AddMinutes(1)))));
        Assert.Contains("CK_Notifications_Lease", pendingWithLease.Message, StringComparison.Ordinal);

        await database.ExecuteAsync(InsertSql, With("@status", "Processing", ("@owner", "worker-a"), ("@until", DateTimeOffset.UtcNow.AddMinutes(1))));
    }

    [Fact]
    public async Task ASecurityEmail_HasNoTenantOrderOrSubject()
    {
        database.RequireAvailable();
        var error = await Assert.ThrowsAsync<SqlException>(
            () => database.ExecuteAsync(InsertSql, With("@kind", "account-confirmation", ("@category", "Security"), ("@role", "AccountHolder"), ("@subject", "someone"))));
        Assert.Contains("CK_Notifications_SecurityShape", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyASentNotification_HasASentAt()
    {
        database.RequireAvailable();
        var error = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(InsertSql, With("@sentAt", DateTimeOffset.UtcNow)));
        Assert.Contains("CK_Notifications_SentAt", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TemplateData_MustBeJson()
    {
        database.RequireAvailable();
        var error = await Assert.ThrowsAsync<SqlException>(
            () => database.ExecuteAsync(InsertSql.Replace("'{}'", "'not json'", StringComparison.Ordinal), Valid()));
        Assert.Contains("CK_Notifications_TemplateData", error.Message, StringComparison.Ordinal);
    }

    private async Task<Guid> InsertNotificationAsync()
    {
        var parameters = Valid();
        await database.ExecuteAsync(InsertSql, parameters);
        return (Guid)parameters.Single(p => p.Item1 == "@id").Item2;
    }

    [Fact]
    public async Task ADeliveryAttempt_NeedsItsNotification_AndAValidOutcome()
    {
        database.RequireAvailable();
        const string insert = "INSERT INTO DeliveryAttempts (NotificationId, Number, StartedAt, CompletedAt, Outcome) VALUES (@n, @number, SYSDATETIMEOFFSET(), @completed, @outcome)";

        var orphan = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(insert, ("@n", Guid.NewGuid()), ("@number", 1), ("@completed", DBNull.Value), ("@outcome", "InFlight")));
        Assert.Contains("FK_DeliveryAttempts_Notifications_NotificationId", orphan.Message, StringComparison.Ordinal);

        var id = await InsertNotificationAsync();
        var badOutcome = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(insert, ("@n", id), ("@number", 1), ("@completed", DateTimeOffset.UtcNow), ("@outcome", "Delivered")));
        Assert.Contains("CK_DeliveryAttempts_Outcome", badOutcome.Message, StringComparison.Ordinal);

        var badNumber = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(insert, ("@n", id), ("@number", 0), ("@completed", DBNull.Value), ("@outcome", "InFlight")));
        Assert.Contains("CK_DeliveryAttempts_Number", badNumber.Message, StringComparison.Ordinal);

        // An attempt is in flight exactly while it has no completion time.
        var inFlightCompleted = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(insert, ("@n", id), ("@number", 1), ("@completed", DateTimeOffset.UtcNow), ("@outcome", "InFlight")));
        Assert.Contains("CK_DeliveryAttempts_Completion", inFlightCompleted.Message, StringComparison.Ordinal);
        var doneUncompleted = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(insert, ("@n", id), ("@number", 1), ("@completed", DBNull.Value), ("@outcome", "Accepted")));
        Assert.Contains("CK_DeliveryAttempts_Completion", doneUncompleted.Message, StringComparison.Ordinal);

        await database.ExecuteAsync(insert, ("@n", id), ("@number", 1), ("@completed", DBNull.Value), ("@outcome", "InFlight"));
        var duplicate = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(insert, ("@n", id), ("@number", 1), ("@completed", DBNull.Value), ("@outcome", "InFlight")));
        Assert.Equal(2627, duplicate.Number);
    }

    [Fact]
    public async Task ACompletedAttempt_NeverChanges_AndNoAttemptIsDeleted_ButAnInFlightOneCompletes()
    {
        database.RequireAvailable();
        var id = await InsertNotificationAsync();
        await database.ExecuteAsync("INSERT INTO DeliveryAttempts (NotificationId, Number, StartedAt, Outcome) VALUES (@n, 1, SYSDATETIMEOFFSET(), 'InFlight')", ("@n", id));

        // The one allowed change: the in-flight attempt is completed.
        await database.ExecuteAsync("UPDATE DeliveryAttempts SET Outcome = 'Transient', CompletedAt = SYSDATETIMEOFFSET(), ErrorCode = 'smtp-421' WHERE NotificationId = @n AND Number = 1", ("@n", id));

        var update = await Assert.ThrowsAsync<SqlException>(
            () => database.ExecuteAsync("UPDATE DeliveryAttempts SET ErrorCode = 'x' WHERE NotificationId = @n AND Number = 1", ("@n", id)));
        Assert.Equal(50401, update.Number);

        var delete = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync("DELETE FROM DeliveryAttempts WHERE NotificationId = @n", ("@n", id)));
        Assert.Equal(50401, delete.Number);

        // A statement that touches no row is not an error.
        await database.ExecuteAsync("UPDATE DeliveryAttempts SET ErrorCode = 'x' WHERE NotificationId = @n AND Number = 99", ("@n", id));
    }

    [Fact]
    public async Task ProtectedContent_IsBounded_AndNeedsItsNotification()
    {
        database.RequireAvailable();
        const string insert = "INSERT INTO ProtectedContents (NotificationId, Ciphertext, ExpiresAt) VALUES (@n, @c, SYSDATETIMEOFFSET())";
        var id = await InsertNotificationAsync();

        var orphan = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(insert, ("@n", Guid.NewGuid()), ("@c", new byte[] { 1 })));
        Assert.Contains("FK_ProtectedContents_Notifications_NotificationId", orphan.Message, StringComparison.Ordinal);

        var empty = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(insert, ("@n", id), ("@c", Array.Empty<byte>())));
        Assert.Contains("CK_ProtectedContents_Ciphertext", empty.Message, StringComparison.Ordinal);

        await database.ExecuteAsync(insert, ("@n", id), ("@c", new byte[] { 1, 2, 3 }));
        var second = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(insert, ("@n", id), ("@c", new byte[] { 1 })));
        Assert.Equal(2627, second.Number);
    }

    [Fact]
    public async Task ANotification_WithAttemptsOrContent_CannotBeDeleted()
    {
        database.RequireAvailable();
        var id = await InsertNotificationAsync();
        await database.ExecuteAsync("INSERT INTO ProtectedContents (NotificationId, Ciphertext, ExpiresAt) VALUES (@n, 0x01, SYSDATETIMEOFFSET())", ("@n", id));

        var error = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync("DELETE FROM Notifications WHERE Id = @n", ("@n", id)));
        Assert.Equal(547, error.Number);
    }

    [Fact]
    public async Task Preferences_OnlyForAnOptionalCategory_AndTheAuditIsAppendOnly()
    {
        database.RequireAvailable();
        var mandatory = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(
            "INSERT INTO NotificationPreferences (Subject, Category, Enabled, UpdatedAt) VALUES ('s-1', 'OrderUpdates', 0, SYSDATETIMEOFFSET())"));
        Assert.Contains("CK_NotificationPreferences_Category", mandatory.Message, StringComparison.Ordinal);

        const string audit = "INSERT INTO PreferenceChanges (Subject, Category, OldValue, NewValue, ChangedAt) VALUES ('s-1', 'MerchantOrderActivity', @old, @new, SYSDATETIMEOFFSET())";
        var noChange = await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync(audit, ("@old", true), ("@new", true)));
        Assert.Contains("CK_PreferenceChanges_Changed", noChange.Message, StringComparison.Ordinal);

        await database.ExecuteAsync(audit, ("@old", true), ("@new", false));
        Assert.Equal(50402, (await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync("UPDATE PreferenceChanges SET NewValue = 1"))).Number);
        Assert.Equal(50402, (await Assert.ThrowsAsync<SqlException>(() => database.ExecuteAsync("DELETE FROM PreferenceChanges"))).Number);
    }

    [Fact]
    public async Task Subjects_AreCaseSensitive()
    {
        database.RequireAvailable();
        const string insert = "INSERT INTO NotificationPreferences (Subject, Category, Enabled, UpdatedAt) VALUES (@s, 'MerchantOrderActivity', 0, SYSDATETIMEOFFSET())";
        await database.ExecuteAsync(insert, ("@s", "Alice"));
        await database.ExecuteAsync(insert, ("@s", "alice"));

        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM NotificationPreferences WHERE Subject = @s", ("@s", "alice")));
    }
}

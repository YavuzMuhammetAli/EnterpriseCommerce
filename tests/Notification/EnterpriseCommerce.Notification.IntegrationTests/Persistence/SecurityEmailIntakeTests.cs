using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Application.Intake;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.IntegrationTests.Persistence;

/// <summary>The durable acceptance of a security email (ADR-042 section 3): one transaction, no race window.</summary>
public sealed class SecurityEmailIntakeTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private const string Link = "https://accounts.example.test/account/confirm-email?token=t0k3n&userId=1";

    private static SecurityEmailRequest Request(Guid deliveryId, string link = Link, string recipient = "Ada@Example.test") =>
        new("svc-identity", deliveryId.ToString("D"), deliveryId, "EmailConfirmation", recipient, link, null, "corr-1");

    private static async Task<SecurityEmailResult> AcceptAsync(StoreHarness harness, SecurityEmailRequest request)
    {
        await using var scope = harness.Scope();
        return await scope.ServiceProvider.GetRequiredService<AcceptSecurityEmail>().AcceptAsync(request, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ANewRequest_StoresTheNotification_TheEncryptedContentAndTheFingerprint_Together()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);
        var deliveryId = Guid.CreateVersion7();

        var result = await AcceptAsync(harness, Request(deliveryId));

        Assert.Equal(SecurityEmailResultKind.New, result.Kind);
        var row = await Rows.NotificationAsync(database, result.NotificationId!.Value);
        Assert.Equal(($"security:svc-identity:{deliveryId:D}", NotificationStatus.Pending, "account-confirmation"), (row.IdempotencyKey, row.Status, row.Kind));
        Assert.Equal(64, row.RequestFingerprint!.Length);
        Assert.True(await Rows.HasContentAsync(database, row.Id));

        // The ciphertext opens to the normalized recipient and the link; the row itself holds neither.
        var ciphertext = await database.ScalarAsync<byte[]>("SELECT Ciphertext FROM ProtectedContents WHERE NotificationId = @id", ("@id", row.Id));
        var opened = harness.Singleton<ISecurityContentProtector>().Unprotect(ciphertext);
        Assert.Equal(("ada@example.test", Link), (opened.Content!.Recipient, opened.Content.Link));
        Assert.DoesNotContain("example.test", System.Text.Encoding.UTF8.GetString(ciphertext), StringComparison.Ordinal);
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM Notifications WHERE CONCAT(Kind, IdempotencyKey, TemplateData, CorrelationId, CausationId, ISNULL(RecipientSubject, '')) COLLATE DATABASE_DEFAULT LIKE '%example.test%' OR CONCAT(IdempotencyKey, TemplateData) COLLATE DATABASE_DEFAULT LIKE '%t0k3n%'"));
    }

    [Fact]
    public async Task ARepeat_WithTheSameContent_IsAReplay_EvenAfterATerminalState_AndDifferentContentIsKeyReuse()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);
        var deliveryId = Guid.CreateVersion7();
        var first = await AcceptAsync(harness, Request(deliveryId));

        var replay = await AcceptAsync(harness, Request(deliveryId));
        Assert.Equal((SecurityEmailResultKind.Replay, first.NotificationId, NotificationStatus.Pending), (replay.Kind, replay.NotificationId, replay.Status));

        // The terminal state removes the content, never the row or its fingerprint.
        await database.ExecuteAsync("DELETE FROM ProtectedContents WHERE NotificationId = @id; UPDATE Notifications SET Status = 'Failed', CompletedAt = SYSDATETIMEOFFSET() WHERE Id = @id", ("@id", first.NotificationId!.Value));
        var afterwards = await AcceptAsync(harness, Request(deliveryId));
        Assert.Equal((SecurityEmailResultKind.Replay, NotificationStatus.Failed), (afterwards.Kind, afterwards.Status));

        var reuse = await AcceptAsync(harness, Request(deliveryId, link: "https://accounts.example.test/account/confirm-email?token=other"));
        Assert.Equal(SecurityEmailResultKind.KeyReuse, reuse.Kind);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE IdempotencyKey = @k", ("@k", $"security:svc-identity:{deliveryId:D}")));
    }

    [Fact]
    public async Task ConcurrentIdenticalRequests_CreateOneRow_AndAnswerNewOnce()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);
        var deliveryId = Guid.CreateVersion7();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => AcceptAsync(harness, Request(deliveryId)), TestContext.Current.CancellationToken)));

        Assert.Equal(1, results.Count(r => r.Kind == SecurityEmailResultKind.New));
        Assert.Equal(15, results.Count(r => r.Kind == SecurityEmailResultKind.Replay));
        Assert.Single(results.Select(r => r.NotificationId).Distinct());
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE IdempotencyKey = @k", ("@k", $"security:svc-identity:{deliveryId:D}")));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ProtectedContents WHERE NotificationId = @id", ("@id", results[0].NotificationId!.Value)));
    }

    [Fact]
    public async Task ConcurrentRequests_WithOneKeyAndDifferentContent_AnswerOneNewAndTheRestKeyReuse()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);
        var deliveryId = Guid.CreateVersion7();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(
            () => AcceptAsync(harness, Request(deliveryId, link: $"https://accounts.example.test/account/confirm-email?token=t{i}")),
            TestContext.Current.CancellationToken)));

        Assert.Equal(1, results.Count(r => r.Kind == SecurityEmailResultKind.New));
        Assert.Equal(7, results.Count(r => r.Kind is SecurityEmailResultKind.KeyReuse or SecurityEmailResultKind.Replay));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE IdempotencyKey = @k", ("@k", $"security:svc-identity:{deliveryId:D}")));
    }

    [Fact]
    public async Task TheStore_FindsByKey_AndRefusesOversizedContent()
    {
        database.RequireAvailable();
        await using var harness = StoreHarness.Create(database);
        await using var scope = harness.Scope();
        var store = scope.ServiceProvider.GetRequiredService<ISecurityEmailStore>();

        Assert.Null(await store.FindAsync("security:svc-identity:nothing", TestContext.Current.CancellationToken));
        var notification = Seed.Security(await Seed.DatabaseNowAsync(database));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AddAsync(notification, new byte[4097], new string('a', 64), TestContext.Current.CancellationToken));
        Assert.True((await store.AddAsync(notification, [1], new string('a', 64), TestContext.Current.CancellationToken)).Added);
        var found = await store.FindAsync(notification.IdempotencyKey, TestContext.Current.CancellationToken);
        Assert.Equal((notification.Id, NotificationStatus.Pending, new string('a', 64)), (found!.NotificationId, found.Status, found.Fingerprint));
    }
}

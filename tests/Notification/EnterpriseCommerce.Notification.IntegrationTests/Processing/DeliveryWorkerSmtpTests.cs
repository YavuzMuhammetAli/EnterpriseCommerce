using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Application.Intake;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;

namespace EnterpriseCommerce.Notification.IntegrationTests.Processing;

/// <summary>
/// The delivery worker with the <b>real</b> SMTP adapter and the <b>real</b> renderer, both composed from configuration as the
/// host does, against a scripted fake SMTP server (<see cref="FakeSmtpServer" />, not a real provider) and a real database.
/// The services that M5 implements (the order context, the address and the merchant directory) are still fakes.
/// </summary>
public sealed class DeliveryWorkerSmtpTests : IAsyncLifetime
{
    private readonly SqlServerTestDatabase database = new();

    public ValueTask InitializeAsync() => database.InitializeAsync();

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private StoreHarness Harness(FakeSmtpServer server) => StoreHarness.Create(
        database,
        services =>
        {
            services.AddSingleton<IOrderNotificationContextClient, FakeOrders>();
            services.AddSingleton<IRecipientAddressResolver, FakeAddresses>();
            services.AddSingleton<IMerchantRecipientDirectory, FakeDirectory>();
        },
        new Dictionary<string, string?>
        {
            ["Notification:Email:Provider"] = "DevelopmentSink",
            ["Notification:Email:Host"] = "127.0.0.1",
            ["Notification:Email:Port"] = server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Notification:Email:Security"] = "None",
            ["Notification:Email:FromAddress"] = "notifications@example.test",
            ["Notification:Email:Timeout"] = "00:00:02",
            ["Notification:Delivery:LeaseDuration"] = "00:00:30",
        });

    private static async Task<Guid> AcceptAsync(StoreHarness harness)
    {
        var deliveryId = Guid.CreateVersion7();
        await using var scope = harness.Scope();
        var result = await scope.ServiceProvider.GetRequiredService<AcceptSecurityEmail>().AcceptAsync(
            new SecurityEmailRequest("svc-identity", deliveryId.ToString("D"), deliveryId, "PasswordReset", "Ada@Example.test", "https://accounts.example.test/account/reset-password?token=abc&x=1", null, "corr-1"),
            TestContext.Current.CancellationToken);
        Assert.Equal(SecurityEmailResultKind.New, result.Kind);
        return result.NotificationId!.Value;
    }

    private static async Task<MimeMessage> ParseAsync(byte[] raw)
    {
        using var stream = new MemoryStream(raw);
        return await MimeMessage.LoadAsync(stream, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ASecurityEmail_IsRendered_Sent_AndRecordedWithTheProvidersId()
    {
        database.RequireAvailable();
        await using var server = FakeSmtpServer.Start();
        await using var harness = Harness(server);
        var id = await AcceptAsync(harness);

        Assert.Equal(1, await harness.Singleton<DeliveryRunner>().RunOnceAsync(TestContext.Current.CancellationToken));

        var row = await Rows.NotificationAsync(database, id);
        Assert.Equal((NotificationStatus.Sent, "ABC123"), (row.Status, row.ProviderMessageId));
        var attempt = Assert.Single(await Rows.AttemptsAsync(database, id));
        Assert.Equal(AttemptOutcome.Accepted, attempt.Outcome);
        Assert.False(await Rows.HasContentAsync(database, id));

        var mime = await ParseAsync(Assert.Single(server.Messages));
        Assert.Equal($"{id:D}@example.test", mime.MessageId);
        Assert.Equal("ada@example.test", ((MailboxAddress)mime.To.Single()).Address);
        Assert.Equal("Reset your password", mime.Subject);
        var alternative = Assert.IsType<MultipartAlternative>(mime.Body);
        Assert.Contains("https://accounts.example.test/account/reset-password?token=abc&x=1", ((TextPart)alternative[0]).Text, StringComparison.Ordinal);
        Assert.Contains("&amp;x=1", ((TextPart)alternative[1]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACustomerNotification_IsRenderedFromItsData_AndSent()
    {
        database.RequireAvailable();
        await using var server = FakeSmtpServer.Start();
        await using var harness = Harness(server);
        var now = await Seed.DatabaseNowAsync(database);
        var notification = Seed.Customer(now.AddSeconds(-1));
        await Seed.InsertAsync(database, notification);

        await harness.Singleton<DeliveryRunner>().RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(NotificationStatus.Sent, (await Rows.NotificationAsync(database, notification.Id)).Status);
        var mime = await ParseAsync(Assert.Single(server.Messages));
        Assert.Equal("Your order EC-0000000042 is confirmed", mime.Subject);
        var text = ((TextPart)Assert.IsType<MultipartAlternative>(mime.Body)[0]).Text;
        Assert.Contains("Order total: 59.90 EUR", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFourHundredReply_SchedulesARetry_AndKeepsTheContent()
    {
        database.RequireAvailable();
        await using var server = FakeSmtpServer.Start(script => script.RcptReply = "450 4.2.1 Mailbox busy");
        await using var harness = Harness(server);
        var id = await AcceptAsync(harness);

        await harness.Singleton<DeliveryRunner>().RunOnceAsync(TestContext.Current.CancellationToken);

        var row = await Rows.NotificationAsync(database, id);
        Assert.Equal((NotificationStatus.RetryScheduled, "smtp-450"), (row.Status, row.LastErrorCode));
        Assert.True(row.NextAttemptAt > await Seed.DatabaseNowAsync(database));
        Assert.True(await Rows.HasContentAsync(database, id));
        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task APermanentRejection_FailsTheNotification()
    {
        database.RequireAvailable();
        await using var server = FakeSmtpServer.Start(script => script.RcptReply = "550 5.1.1 No such mailbox");
        await using var harness = Harness(server);
        var id = await AcceptAsync(harness);

        await harness.Singleton<DeliveryRunner>().RunOnceAsync(TestContext.Current.CancellationToken);

        var row = await Rows.NotificationAsync(database, id);
        Assert.Equal((NotificationStatus.Failed, "smtp-550"), (row.Status, row.LastErrorCode));
        Assert.False(await Rows.HasContentAsync(database, id));
    }

    [Fact]
    public async Task ADropAfterData_TwiceInARow_NeedsAnOperator_AndIsNeverCountedAsSent()
    {
        database.RequireAvailable();
        await using var server = FakeSmtpServer.Start(script => script.AfterData = AfterData.Drop);
        await using var harness = Harness(server);
        var id = await AcceptAsync(harness);
        var runner = harness.Singleton<DeliveryRunner>();

        await runner.RunOnceAsync(TestContext.Current.CancellationToken);
        var first = await Rows.NotificationAsync(database, id);
        Assert.Equal((NotificationStatus.RetryScheduled, "ambiguous"), (first.Status, first.LastErrorCode));
        Assert.Equal("disconnected-after-data", Assert.Single(await Rows.AttemptsAsync(database, id)).ErrorCode);

        await database.ExecuteAsync("UPDATE Notifications SET NextAttemptAt = DATEADD(minute, -1, SYSDATETIMEOFFSET()) WHERE Id = @id", ("@id", id));
        await runner.RunOnceAsync(TestContext.Current.CancellationToken);

        var second = await Rows.NotificationAsync(database, id);
        Assert.Equal((NotificationStatus.RequiresIntervention, "ambiguous-twice"), (second.Status, second.LastErrorCode));
        Assert.Equal([AttemptOutcome.Ambiguous, AttemptOutcome.Ambiguous], (await Rows.AttemptsAsync(database, id)).Select(a => a.Outcome));

        // Both sends carried the same Message-ID, so a receiver that deduplicates sees one message.
        var ids = await Task.WhenAll(server.Messages.Select(async raw => (await ParseAsync(raw)).MessageId));
        Assert.Equal(2, ids.Length);
        Assert.Equal($"{id:D}@example.test", Assert.Single(ids.Distinct()));
    }

    [Fact]
    public async Task ARelayDenial_NeedsAnOperator()
    {
        database.RequireAvailable();
        await using var server = FakeSmtpServer.Start(script => script.RcptReply = "550 5.7.1 Relay access denied");
        await using var harness = Harness(server);
        var id = await AcceptAsync(harness);

        await harness.Singleton<DeliveryRunner>().RunOnceAsync(TestContext.Current.CancellationToken);

        var row = await Rows.NotificationAsync(database, id);
        Assert.Equal((NotificationStatus.RequiresIntervention, "smtp-550"), (row.Status, row.LastErrorCode));
    }
}

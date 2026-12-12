using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Application.Intake;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EnterpriseCommerce.Notification.IntegrationTests.Processing;

internal sealed class FakeSender : IEmailSender
{
    public ConcurrentQueue<EmailMessage> Messages { get; } = new();

    public Func<EmailMessage, EmailSendResult> Respond { get; set; } = _ => EmailSendResult.Accepted(TimeSpan.FromMilliseconds(12), "provider-id");

    public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        Messages.Enqueue(message);
        return Task.FromResult(Respond(message));
    }
}

internal sealed class FakeRenderer : ITemplateRenderer
{
    public RenderedEmail Render(NotificationKind kind, int templateVersion, string culture, IReadOnlyDictionary<string, string> data, string? link) =>
        new($"Subject {kind.Key}", "text body", "<p>html body</p>", templateVersion, culture);
}

internal sealed class FakeOrders : IOrderNotificationContextClient
{
    public Task<OrderContextAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken) =>
        Task.FromResult(OrderContextAnswer.Found(new OrderNotificationContext(orderId, Seed.TenantId, Seed.OrderNumber, $"customer-{orderId:N}", "Confirmed", "EUR", 59.90m, 2)));
}

internal sealed class FakeAddresses : IRecipientAddressResolver
{
    public Task<AddressAnswer> ResolveAsync(string subject, string? correlationId, CancellationToken cancellationToken) =>
        Task.FromResult(AddressAnswer.Deliverable($"{subject}@example.test"));
}

internal sealed class FakeDirectory : IMerchantRecipientDirectory
{
    public Task<MerchantRecipientsAnswer> GetAsync(Guid tenantId, string? correlationId, CancellationToken cancellationToken) =>
        Task.FromResult(MerchantRecipientsAnswer.Found([new MerchantRecipient("owner-1", MerchantRecipientRole.Owner), new MerchantRecipient("admin-1", MerchantRecipientRole.Admin)]));
}

/// <summary>The delivery worker end to end on a real database, with fake ports: no email is ever sent anywhere.</summary>
public sealed class DeliveryWorkerTests : IAsyncLifetime
{
    // xUnit builds one instance per test, so every test has its own throwaway database and no test depends on another's rows.
    private readonly SqlServerTestDatabase database = new();

    public ValueTask InitializeAsync() => database.InitializeAsync();

    public ValueTask DisposeAsync() => database.DisposeAsync();

    private readonly FakeSender _sender = new();

    private StoreHarness Harness(IDictionary<string, string?>? settings = null) => StoreHarness.Create(
        database,
        services =>
        {
            services.AddSingleton<IEmailSender>(_sender);
            services.AddSingleton<ITemplateRenderer, FakeRenderer>();
            services.AddSingleton<IOrderNotificationContextClient, FakeOrders>();
            services.AddSingleton<IRecipientAddressResolver, FakeAddresses>();
            services.AddSingleton<IMerchantRecipientDirectory, FakeDirectory>();
        },
        settings);

    private static SecurityEmailRequest Request(string link = "https://accounts.example.test/account/reset-password?token=abc") =>
        new("svc-identity", null, null, "PasswordReset", "Ada@Example.test", link, null, "corr-1");

    private static async Task<Guid> AcceptAsync(StoreHarness harness)
    {
        var deliveryId = Guid.CreateVersion7();
        await using var scope = harness.Scope();
        var result = await scope.ServiceProvider.GetRequiredService<AcceptSecurityEmail>().AcceptAsync(
            Request() with { IdempotencyKey = deliveryId.ToString("D"), DeliveryId = deliveryId }, TestContext.Current.CancellationToken);
        Assert.Equal(SecurityEmailResultKind.New, result.Kind);
        return result.NotificationId!.Value;
    }

    [Fact]
    public async Task ASecurityEmail_IsDelivered_TheContentIsGone_AndTheAttemptIsRecorded()
    {
        database.RequireAvailable();
        await using var harness = Harness();
        var id = await AcceptAsync(harness);

        var claimed = await harness.Singleton<DeliveryRunner>().RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, claimed);
        var message = Assert.Single(_sender.Messages);
        Assert.Equal((id, "ada@example.test"), (message.NotificationId, message.Recipient));
        var row = await Rows.NotificationAsync(database, id);
        Assert.Equal((NotificationStatus.Sent, "provider-id", null), (row.Status, row.ProviderMessageId, row.LeaseOwner));
        Assert.NotNull(row.SentAt);
        var attempt = Assert.Single(await Rows.AttemptsAsync(database, id));
        Assert.Equal((AttemptOutcome.Accepted, 12), (attempt.Outcome, attempt.DurationMs));
        Assert.False(await Rows.HasContentAsync(database, id));
    }

    [Fact]
    public async Task ABatch_IsProcessedInBoundedSteps_EveryNotificationOnce()
    {
        database.RequireAvailable();
        await using var harness = Harness(new Dictionary<string, string?> { ["Notification:Delivery:BatchSize"] = "20", ["Notification:Delivery:MaxParallelism"] = "4" });
        var now = await Seed.DatabaseNowAsync(database);
        var notifications = Enumerable.Range(0, 30).Select(i => Seed.Customer(now.AddSeconds(-30 + i))).ToArray();
        await Seed.InsertAsync(database, notifications);
        var runner = harness.Singleton<DeliveryRunner>();

        Assert.Equal(20, await runner.RunOnceAsync(TestContext.Current.CancellationToken));
        Assert.Equal(10, await runner.RunOnceAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await runner.RunOnceAsync(TestContext.Current.CancellationToken));

        Assert.Equal(30, _sender.Messages.Select(m => m.NotificationId).Distinct().Count());
        foreach (var notification in notifications)
        {
            var row = await Rows.NotificationAsync(database, notification.Id);
            Assert.Equal(NotificationStatus.Sent, row.Status);
            Assert.StartsWith("customer-", row.RecipientSubject, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ATransientFailure_IsRetried_WhenItIsDue_AndTheHistoryKeepsBothAttempts()
    {
        database.RequireAvailable();
        await using var harness = Harness();
        var id = await AcceptAsync(harness);
        _sender.Respond = _ => EmailSendResult.Transient("smtp-421", TimeSpan.FromMilliseconds(5));
        var runner = harness.Singleton<DeliveryRunner>();

        await runner.RunOnceAsync(TestContext.Current.CancellationToken);

        var row = await Rows.NotificationAsync(database, id);
        Assert.Equal((NotificationStatus.RetryScheduled, "smtp-421"), (row.Status, row.LastErrorCode));
        Assert.True(row.NextAttemptAt > await Seed.DatabaseNowAsync(database));
        Assert.True(await Rows.HasContentAsync(database, id));

        // Not due yet: nothing is claimed.
        Assert.Equal(0, await runner.RunOnceAsync(TestContext.Current.CancellationToken));

        _sender.Respond = _ => EmailSendResult.Accepted(TimeSpan.FromMilliseconds(5));
        await database.ExecuteAsync("UPDATE Notifications SET NextAttemptAt = DATEADD(minute, -1, SYSDATETIMEOFFSET()) WHERE Id = @id", ("@id", id));
        Assert.Equal(1, await runner.RunOnceAsync(TestContext.Current.CancellationToken));

        Assert.Equal(NotificationStatus.Sent, (await Rows.NotificationAsync(database, id)).Status);
        Assert.Equal([AttemptOutcome.Transient, AttemptOutcome.Accepted], (await Rows.AttemptsAsync(database, id)).Select(a => a.Outcome));
        Assert.False(await Rows.HasContentAsync(database, id));
    }

    [Fact]
    public async Task AMerchantNotification_FansOutToItsRecipients_WhoAreThenDelivered()
    {
        database.RequireAvailable();
        await using var harness = Harness();
        var now = await Seed.DatabaseNowAsync(database);
        var parent = Seed.MerchantParent(now.AddSeconds(-1));
        await Seed.InsertAsync(database, parent);
        var runner = harness.Singleton<DeliveryRunner>();

        Assert.Equal(1, await runner.RunOnceAsync(TestContext.Current.CancellationToken));
        Assert.Equal((NotificationStatus.Suppressed, "fanned-out"), ((await Rows.NotificationAsync(database, parent.Id)).Status, (await Rows.NotificationAsync(database, parent.Id)).LastErrorCode));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND RecipientSubject IS NOT NULL", ("@o", parent.OrderId!.Value)));

        Assert.Equal(2, await runner.RunOnceAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["admin-1@example.test", "owner-1@example.test"], _sender.Messages.Select(m => m.Recipient).Order());
    }

    [Fact]
    public async Task WithoutRealAdapters_NothingIsEverReportedAsSent()
    {
        database.RequireAvailable();

        // No fakes and no email provider: the real renderer renders, and the "not configured" fallbacks refuse.
        await using var harness = StoreHarness.Create(database);
        var securityId = await AcceptAsync(harness);
        var now = await Seed.DatabaseNowAsync(database);
        var customer = Seed.Customer(now.AddSeconds(-1));
        await Seed.InsertAsync(database, customer);

        await harness.Singleton<DeliveryRunner>().RunOnceAsync(TestContext.Current.CancellationToken);

        var security = await Rows.NotificationAsync(database, securityId);
        Assert.Equal((NotificationStatus.RequiresIntervention, "email-provider-not-configured"), (security.Status, security.LastErrorCode));
        var deferred = await Rows.NotificationAsync(database, customer.Id);
        Assert.Equal((NotificationStatus.RetryScheduled, "order-unavailable"), (deferred.Status, deferred.LastErrorCode));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Status = 'Sent' AND Id IN (@a, @b)", ("@a", securityId), ("@b", customer.Id)));
        Assert.Empty(await Rows.AttemptsAsync(database, customer.Id));
    }

    [Fact]
    public async Task TheMeters_CountAttemptsDeliveriesAndTheProviderDuration_WithBoundedLabels()
    {
        database.RequireAvailable();
        await using var harness = Harness();
        var counts = new ConcurrentDictionary<string, long>();
        var durations = new ConcurrentBag<double>();
        var labels = new ConcurrentBag<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == NotificationMetrics.MeterName)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var tag = tags.ToArray().Select(t => $"{t.Key}={t.Value}").FirstOrDefault() ?? string.Empty;
            counts.AddOrUpdate($"{instrument.Name}|{tag}", value, (_, current) => current + value);
            foreach (var t in tags)
            {
                labels.Add(t.Key);
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (instrument.Name == "notification.provider.duration")
            {
                durations.Add(value);
            }
        });
        listener.Start();
        var id = await AcceptAsync(harness);

        await harness.Singleton<DeliveryRunner>().RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.True(counts.GetValueOrDefault("notification.attempts|outcome=accepted") >= 1);
        Assert.True(counts.GetValueOrDefault("notification.deliveries|outcome=sent") >= 1);
        Assert.Contains(12d, durations);
        Assert.All(labels, key => Assert.True(key is "outcome" or "reason"));
        Assert.NotEqual(Guid.Empty, id);
    }

    [Fact]
    public async Task TheBackgroundWorker_ProcessesWhatIsStaged_AsSoonAsItIsWoken()
    {
        database.RequireAvailable();

        // A one-minute poll: only the wake-up can make it prompt.
        await using var harness = Harness(new Dictionary<string, string?> { ["Notification:Delivery:PollInterval"] = "00:01:00" });
        var worker = harness.Provider.GetServices<IHostedService>().OfType<DeliveryWorker>().Single();
        var state = harness.Singleton<DeliveryWorkerState>();
        await worker.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WaitAsync(() => Task.FromResult(state.Status.LastCycleAt is not null));
            var id = await AcceptAsync(harness);
            harness.Singleton<IDeliveryWakeSignal>().Wake();

            await WaitAsync(() => Task.FromResult(_sender.Messages.Any(m => m.NotificationId == id)));
            await WaitAsync(async () => (await Rows.NotificationAsync(database, id)).Status == NotificationStatus.Sent);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}

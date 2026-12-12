using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure.Email;
using EnterpriseCommerce.Notification.Infrastructure.Messaging;
using EnterpriseCommerce.Notification.Infrastructure.Persistence;
using EnterpriseCommerce.Notification.Infrastructure.Processing;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Notification.IntegrationTests.Kafka;
using EnterpriseCommerce.Notification.IntegrationTests.Processing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.IntegrationTests.Measurements;

/// <summary>
/// Local measurements (PHASE_10_NOTIFICATION.md, section 14): opt-in with <c>EC_TEST_MEASURE=true</c>, never part of a normal
/// run or of CI. They report what one developer machine measured against the Compose SQL Server and Kafka, through the
/// in-memory test server with real RS256 tokens and the <b>scripted fake SMTP server</b> (no real provider), with the three
/// resolution services replaced by instant fakes: the figures are Notification's own cost (HTTP pipeline, token validation,
/// SQL transactions and locks, the inbox, the renderer, the SMTP conversation with a loopback fake), not a deployment's. Every
/// outcome is counted, none is excluded. They set no target and guarantee nothing. Results are appended to
/// <c>EC_TEST_MEASURE_OUTPUT</c> when set.
/// </summary>
public sealed class NotificationMeasurements(SecurityEmailApiFixture fixture) : IClassFixture<SecurityEmailApiFixture>
{
    private const string EnabledVariable = "EC_TEST_MEASURE";
    private const string OutputVariable = "EC_TEST_MEASURE_OUTPUT";
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    // The attempts are append-only: the trigger is switched off for the cleanup between scenarios only.
    private async Task ResetAsync() => await fixture.Database.ExecuteAsync(
        "DISABLE TRIGGER TR_DeliveryAttempts_AppendOnly ON DeliveryAttempts; DELETE FROM DeliveryAttempts; ENABLE TRIGGER TR_DeliveryAttempts_AppendOnly ON DeliveryAttempts;"
        + " DELETE FROM ProtectedContents; DELETE FROM ProcessedEvents; DELETE FROM Notifications;");

    [Fact]
    public async Task SecurityEmailAcceptance_FromThePostToTheAnswer202()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        await ResetAsync();
        using var client = fixture.Api.CreateClient();
        var token = fixture.ServiceToken();

        var outcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < 10; i++)
        {
            using var warm = await PostAsync(client, token);
        }

        var sequential = new List<double>();
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < 200; i++)
        {
            var began = Stopwatch.GetTimestamp();
            using var response = await PostAsync(client, token);
            sequential.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            Count(outcomes, response.StatusCode);
        }

        Report("security email accepted, POST to 202 (token validation, validation, encryption, one transaction), sequential", 1, 200, Stopwatch.GetElapsedTime(started), sequential, outcomes);

        var concurrent = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var (elapsed, latencies) = await RunAsync(16, 25, async (_, _) =>
        {
            using var response = await PostAsync(client, token);
            Count(concurrent, response.StatusCode);
        });
        Report("security email accepted, POST to 202, 16 concurrent callers", 16, 400, elapsed, latencies, concurrent);
    }

    [Fact]
    public async Task ClaimThroughput_ByOneFourAndEightClaimers()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        await using var harness = StoreHarness.Create(fixture.Database);
        var store = harness.Singleton<DeliveryClaimStore>();

        foreach (var claimers in new[] { 1, 4, 8 })
        {
            await ResetAsync();
            var now = await Seed.DatabaseNowAsync(fixture.Database);
            await Seed.InsertAsync(fixture.Database, [.. Enumerable.Range(1, 2000).Select(i => Seed.Customer(now.AddSeconds(-i)))]);
            var latencies = new ConcurrentBag<double>();
            var claimed = new ConcurrentBag<Guid>();
            var started = Stopwatch.GetTimestamp();
            await Task.WhenAll(Enumerable.Range(0, claimers).Select(_ => Task.Run(
                async () =>
                {
                    while (true)
                    {
                        var began = Stopwatch.GetTimestamp();
                        var batch = await store.ClaimAsync(20, Lease, TestContext.Current.CancellationToken);
                        if (batch.Count == 0)
                        {
                            return;
                        }

                        latencies.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                        foreach (var claim in batch)
                        {
                            claimed.Add(claim.NotificationId);
                        }
                    }
                },
                TestContext.Current.CancellationToken)));
            var elapsed = Stopwatch.GetElapsedTime(started);

            Assert.Equal(2000, claimed.Count);
            Assert.Equal(2000, claimed.Distinct().Count());
            Report($"claim of due notifications in batches of 20 (latency per claim call), {claimers} concurrent claimers, 2000 due rows (no row claimed twice, asserted)", claimers, 2000, elapsed, [.. latencies], null);
        }
    }

    [Fact]
    public async Task ProviderLatency_AgainstTheScriptedFakeServer()
    {
        RequireEnabled();
        await using var server = FakeSmtpServer.Start();
        var settings = new EmailSettings(EmailProviderKind.DevelopmentSink, "127.0.0.1", server.Port, SmtpSecurity.None, null, null, "notifications@example.test", "EnterpriseCommerce", "example.test", TimeSpan.FromSeconds(10));
        var sender = new SmtpEmailSender(settings, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<SmtpEmailSender>.Instance);
        EmailMessage Message() => new(Guid.CreateVersion7(), "ada@example.test", "Your order EC-0000000042 is confirmed", "Text body of the confirmation.", "<p>Html body of the confirmation.</p>");

        for (var i = 0; i < 10; i++)
        {
            await sender.SendAsync(Message(), TestContext.Current.CancellationToken);
        }

        var outcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var sequential = new List<double>();
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < 200; i++)
        {
            var result = await sender.SendAsync(Message(), TestContext.Current.CancellationToken);
            sequential.Add(result.Duration.TotalMilliseconds);
            outcomes.AddOrUpdate(result.Outcome.ToString(), 1, (_, count) => count + 1);
        }

        Report("SMTP send to the scripted fake server (connect, EHLO, MAIL, RCPT, DATA, QUIT), adapter-reported duration, sequential", 1, 200, Stopwatch.GetElapsedTime(started), sequential, outcomes);

        var concurrent = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var (elapsed, latencies) = await RunAsync(8, 25, async (_, _) =>
        {
            var result = await sender.SendAsync(Message(), TestContext.Current.CancellationToken);
            concurrent.AddOrUpdate(result.Outcome.ToString(), 1, (_, count) => count + 1);
        });
        Report("SMTP send to the scripted fake server, 8 concurrent senders", 8, 200, elapsed, latencies, concurrent);
    }

    [Fact]
    public async Task EventToSent_FromTheBrokerToTheCustomersAcceptedEmail()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await ResetAsync();
        await using var server = FakeSmtpServer.Start();
        await using var topics = await Topics.CreateAsync();
        await using var host = Host(topics, server, consume: true, deliver: true);
        _ = host.Services;

        // One warm-up fact (not measured), then 40 sequential facts: publish, then wait for the customer's row to be Sent.
        await PublishAndAwaitSentAsync(topics, Guid.CreateVersion7());
        var latencies = new List<double>();
        var all = new List<double>();
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < 40; i++)
        {
            var (customer, everything) = await PublishAndAwaitSentAsync(topics, Guid.CreateVersion7());
            latencies.Add(customer);
            all.Add(everything);
        }

        Report("OrderConfirmed published to the customer's email accepted by the provider (consume, stage, claim, resolve, render, send; delivery polls every 100 ms), sequential", 1, 40, Stopwatch.GetElapsedTime(started), latencies, null);
        Report("the same, until the merchant's two emails (fan-out parent and its two children) are also accepted", 1, 40, TimeSpan.FromMilliseconds(all.Sum()), all, null);
        Assert.Equal(41 * 3, server.Messages.Count);
    }

    [Fact]
    public async Task InboxThroughput_ABacklogOfOrderConfirmed_AppliedByTheConsumer()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        await ResetAsync();
        const int Count = 500;
        await using var server = FakeSmtpServer.Start();
        await using var topics = await Topics.CreateAsync();
        for (var i = 0; i < Count; i++)
        {
            var confirmed = TestEvents.OrderConfirmed(Guid.CreateVersion7());
            await topics.Orders.PublishAsync(TestEvents.Merchant.ToString("D"), confirmed.ToJsonString(), TestEvents.Headers(confirmed));
        }

        var started = Stopwatch.GetTimestamp();
        await using var host = Host(topics, server, consume: true, deliver: false);
        _ = host.Services;
        await Eventually.TrueAsync(async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM ProcessedEvents") >= Count, TimeSpan.FromMinutes(2), "the consumer applies the backlog");
        var elapsed = Stopwatch.GetElapsedTime(started);

        Assert.Equal(Count * 2, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications"));
        Report("inbox consumer stages a backlog of OrderConfirmed (two rows each), 3 partitions (includes host start and group join)", 1, Count, elapsed, [], null);
    }

    [Fact]
    public async Task DuplicateOverhead_TheProcessedEventRecordAnswers()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        await ResetAsync();
        await using var server = FakeSmtpServer.Start();
        await using var topics = await Topics.CreateAsync();
        await using var host = Host(topics, server, consume: false, deliver: false);
        var store = host.Services.GetRequiredService<SqlInboxStore<NotificationDbContext>>();
        var handler = TestEvents.HandlerOf(host, NotificationConsumers.Orders, "OrderConfirmed");
        var first = new List<double>();
        var duplicate = new List<double>();
        for (var i = 0; i < 100; i++)
        {
            var fact = new ConsumedFact(TestEvents.Read(TestEvents.OrderConfirmed(Guid.CreateVersion7())), NotificationConsumers.OrdersGroupId);
            var began = Stopwatch.GetTimestamp();
            var (applied, _) = await store.ApplyAsync(fact, handler, TestContext.Current.CancellationToken);
            first.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            Assert.Equal(InboxResult.Applied, applied);

            began = Stopwatch.GetTimestamp();
            var (again, _) = await store.ApplyAsync(fact, handler, TestContext.Current.CancellationToken);
            duplicate.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            Assert.Equal(InboxResult.Duplicate, again);
        }

        Report("OrderConfirmed applied through the inbox, first delivery (record and two notification rows)", 1, first.Count, TimeSpan.FromMilliseconds(first.Sum()), first, null);
        Report("the same OrderConfirmed delivered again (the processed-event record answers, nothing staged)", 1, duplicate.Count, TimeSpan.FromMilliseconds(duplicate.Sum()), duplicate, null);
    }

    [Fact]
    public async Task BacklogRecovery_AThousandNotificationsWaitingAfterAnSmtpOutage()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        await ResetAsync();
        const int Backlog = 1000;
        await using var server = FakeSmtpServer.Start(script => script.Greeting = "421 4.3.2 Service not available");
        await using var topics = await Topics.CreateAsync();
        await using var host = Host(topics, server, consume: false, deliver: true, tenant: Seed.TenantId);
        _ = host.Services;

        // The outage: a thousand customer notifications become due while the provider answers 421; each is deferred for a retry.
        var now = await Seed.DatabaseNowAsync(fixture.Database);
        await Seed.InsertAsync(fixture.Database, [.. Enumerable.Range(1, Backlog).Select(i => Seed.Customer(now.AddSeconds(-i)))]);
        await Eventually.TrueAsync(
            async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Status = 'RetryScheduled'") == Backlog,
            TimeSpan.FromMinutes(3),
            "every notification is deferred for a retry");
        Assert.Empty(server.Messages);

        // The recovery: the provider answers again and the retries are due. The clock runs until the backlog is sent.
        server.Script.Greeting = "220 fake.test ESMTP ready";
        await fixture.Database.ExecuteAsync("UPDATE Notifications SET NextAttemptAt = DATEADD(MINUTE, -1, SYSDATETIMEOFFSET()) WHERE Status = 'RetryScheduled'");
        var started = Stopwatch.GetTimestamp();
        await Eventually.TrueAsync(
            async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE Status = 'Sent'") == Backlog,
            TimeSpan.FromMinutes(5),
            "the backlog is sent");
        var elapsed = Stopwatch.GetElapsedTime(started);

        Assert.Equal(Backlog, server.Messages.Count);
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) - COUNT(DISTINCT Id) FROM Notifications"));
        Report($"backlog recovery: {Backlog} deferred notifications sent after the provider recovered (batch 20, parallelism 4, poll 100 ms; one message each, asserted)", 4, Backlog, elapsed, [], null);
    }

    // ---- helpers ----

    /// <summary>Publishes an <c>OrderConfirmed</c>, then waits until the customer's row and then all three rows are <c>Sent</c>; the two times in milliseconds.</summary>
    private async Task<(double Customer, double All)> PublishAndAwaitSentAsync(Topics topics, Guid orderId)
    {
        var confirmed = TestEvents.OrderConfirmed(orderId);
        var began = Stopwatch.GetTimestamp();
        await topics.Orders.PublishAsync(TestEvents.Merchant.ToString("D"), confirmed.ToJsonString(), TestEvents.Headers(confirmed));
        var customer = 0d;
        while (true)
        {
            var sent = await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Status = 'Sent'", ("@o", orderId));
            var customerSent = await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE OrderId = @o AND Kind = 'order-confirmed' AND Status = 'Sent'", ("@o", orderId));
            if (customerSent == 1 && customer == 0)
            {
                customer = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
            }

            if (sent == 3)
            {
                return (customer, Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            }

            if (Stopwatch.GetElapsedTime(began) > TimeSpan.FromSeconds(60))
            {
                Assert.Fail($"Order {orderId}: {sent} of 3 notifications were sent within a minute.");
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>The real host on the throwaway database, the three resolution services replaced by instant fakes, SMTP to the fake server.</summary>
    private WebApplicationFactory<Program> Host(Topics topics, FakeSmtpServer server, bool consume, bool deliver, Guid? tenant = null) =>
        fixture.CreateFactory(configure: builder =>
        {
            builder.UseSetting("Notification:Delivery:Enabled", deliver ? "true" : "false");
            builder.UseSetting("Notification:Delivery:PollInterval", "00:00:00.100");
            builder.UseSetting("Notification:Email:Provider", "DevelopmentSink");
            builder.UseSetting("Notification:Email:Host", "127.0.0.1");
            builder.UseSetting("Notification:Email:Port", server.Port.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Notification:Email:Security", "None");
            builder.UseSetting("Notification:Email:FromAddress", "notifications@example.test");
            builder.UseSetting("Notification:Email:Timeout", "00:00:03");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IOrderNotificationContextClient>(new MeasuredOrders(tenant ?? TestEvents.Merchant));
                services.AddSingleton<IRecipientAddressResolver, FakeAddresses>();
                services.AddSingleton<IMerchantRecipientDirectory, FakeDirectory>();
            });
            if (!consume)
            {
                return;
            }

            builder.UseSetting("Notification:Kafka:BootstrapServers", KafkaTestEnvironment.BootstrapServers);
            builder.UseSetting("Notification:Kafka:MessageTimeout", "00:00:10");
            Consumer(builder, "OrderConsumer", topics.Orders, topics.OrdersDeadLetters);
            Consumer(builder, "PaymentConsumer", topics.Payments, topics.PaymentsDeadLetters);
            Consumer(builder, "FulfillmentConsumer", topics.Fulfillments, topics.FulfillmentsDeadLetters);
        });

    private static void Consumer(IWebHostBuilder builder, string section, KafkaTestTopic source, KafkaTestTopic deadLetters)
    {
        builder.UseSetting($"Notification:{section}:Topic", source.Name);
        builder.UseSetting($"Notification:{section}:GroupId", $"test.notification.{section}.{Guid.NewGuid():N}");
        builder.UseSetting($"Notification:{section}:DeadLetterTopic", deadLetters.Name);
        builder.UseSetting($"Notification:{section}:RetryInitialBackoff", "00:00:00.050");
        builder.UseSetting($"Notification:{section}:RetryMaxBackoff", "00:00:00.200");
    }

    /// <summary>An instant Order: the order belongs to the test tenant of the events, whatever its ID.</summary>
    private sealed class MeasuredOrders(Guid tenant) : IOrderNotificationContextClient
    {
        public Task<OrderContextAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken) =>
            Task.FromResult(OrderContextAnswer.Found(new OrderNotificationContext(orderId, tenant, TestEvents.OrderNumber, $"customer-{orderId:N}", "Confirmed", "EUR", 59.97m, 2)));
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string token)
    {
        var deliveryId = Guid.CreateVersion7();
        return await SecurityEmailApiFixture.PostAsync(client, token, SecurityEmailApiFixture.Body(deliveryId, $"ada-{deliveryId:N}@example.test", $"s3cr3t{deliveryId:N}"), deliveryId.ToString("D"));
    }

    private static void Count(ConcurrentDictionary<string, int> outcomes, HttpStatusCode status) =>
        outcomes.AddOrUpdate(((int)status).ToString(CultureInfo.InvariantCulture), 1, (_, count) => count + 1);

    private static void RequireEnabled()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EnabledVariable), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip($"A local measurement: set {EnabledVariable}=true to run it.");
        }
    }

    private static async Task<(TimeSpan Elapsed, List<double> Latencies)> RunAsync(int callers, int perCaller, Func<int, int, Task> call)
    {
        using var start = new Barrier(callers);
        var latencies = new ConcurrentBag<double>();
        var started = Stopwatch.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, callers).Select(caller => Task.Run(
            async () =>
            {
                start.SignalAndWait(TimeSpan.FromSeconds(30));
                for (var i = 0; i < perCaller; i++)
                {
                    var began = Stopwatch.GetTimestamp();
                    await call(caller, i);
                    latencies.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                }
            },
            TestContext.Current.CancellationToken)));
        return (Stopwatch.GetElapsedTime(started), [.. latencies]);
    }

    private static void Report(string scenario, int concurrency, int operations, TimeSpan elapsed, List<double> latencies, IReadOnlyDictionary<string, int>? outcomes)
    {
        latencies.Sort();
        string Percentile(double p) => latencies.Count == 0 ? "-" : latencies[Math.Clamp((int)Math.Ceiling(p * latencies.Count) - 1, 0, latencies.Count - 1)].ToString("0.0", CultureInfo.InvariantCulture);
        var classes = outcomes is null ? "-" : string.Join(", ", outcomes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}: {pair.Value}"));
        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"| {scenario} | {concurrency} | {operations} | {elapsed.TotalSeconds:0.00} s | {operations / elapsed.TotalSeconds:0.0}/s | {Percentile(0.5)} | {Percentile(0.95)} | {Percentile(0.99)} | {classes} |");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable(OutputVariable) is { Length: > 0 } path)
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
    }
}

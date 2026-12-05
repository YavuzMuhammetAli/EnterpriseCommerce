using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Kafka;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Measurements;

/// <summary>
/// Local measurements (PHASE_9_FULFILLMENT.md, section 7): opt-in with <c>EC_TEST_MEASURE=true</c>, never part of a normal
/// run. They report what one developer machine measured through the in-memory test server against the Compose SQL Server
/// (and Kafka for the messaging rows), with real RS256 tokens and a stub Tenant &amp; Merchant and Order over in-process
/// HTTP: the figures are Fulfillment's own cost (HTTP pipeline, token validation, the membership call to a stub, SQL
/// transactions, locks, JSON), not a deployment's. Every outcome is counted, none is excluded. They set no target and
/// guarantee nothing. Results are appended to <c>EC_TEST_MEASURE_OUTPUT</c> when set.
/// </summary>
public sealed class FulfillmentMeasurements(FulfillmentApiFixture fixture) : IClassFixture<FulfillmentApiFixture>
{
    private const string EnabledVariable = "EC_TEST_MEASURE";
    private const string OutputVariable = "EC_TEST_MEASURE_OUTPUT";
    private const string Base = "/api/v1/fulfillment/tenants/";

    [Fact]
    public async Task IntakeToFulfillment_FromTheConfirmedEvent_WithTheHostedWorker()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        var tenant = fixture.NewTenant(out _, out _, out _);
        await using var host = fixture.CreateFactory(configure: builder =>
        {
            builder.UseSetting("Fulfillment:Intake:Enabled", "true");
            builder.UseSetting("Fulfillment:Intake:PollInterval", "00:00:00.100");
        });
        _ = host.Services;
        var latencies = new List<double>();
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < 40; i++)
        {
            var orderId = Guid.CreateVersion7();
            fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, tenant, $"customer-{i}"));
            var began = Stopwatch.GetTimestamp();
            await TestEvents.ApplyAsync(host, TestEvents.Confirmed(orderId, tenant));
            await Eventually.TrueAsync(
                async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)) == 1,
                TimeSpan.FromSeconds(30),
                "the fulfillment is created");
            latencies.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
        }

        Report("OrderConfirmed applied to fulfillment visible (sequential; worker polls every 100 ms, so the floor is about 50 ms)", 1, latencies.Count, Stopwatch.GetElapsedTime(started), latencies, null);
    }

    [Fact]
    public async Task MerchantList_AndDetail()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        var tenant = fixture.NewTenant(out var owner, out _, out _);
        var ids = await SeedAsync(tenant, 200);
        await WarmUpAsync(tenant, owner, ids[0]);

        var listOutcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var (listElapsed, listLatencies) = await RunAsync(16, 25, async (_, i) =>
        {
            using var response = await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments?pageSize=20&page={1 + (i % 10)}", fixture.MerchantToken(owner));
            Count(listOutcomes, response.StatusCode);
        });
        Report("merchant list, 200 fulfillments, pages of 20 (token + membership call included)", 16, 400, listElapsed, listLatencies, listOutcomes);

        var detailOutcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var (detailElapsed, detailLatencies) = await RunAsync(16, 25, async (caller, i) =>
        {
            using var response = await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{ids[(caller * 25 + i) % ids.Count]}", fixture.MerchantToken(owner));
            Count(detailOutcomes, response.StatusCode);
        });
        Report("merchant detail with lines and shipment", 16, 400, detailElapsed, detailLatencies, detailOutcomes);
    }

    [Fact]
    public async Task Transitions_Preparation_AndDispatch()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        var tenant = fixture.NewTenant(out var owner, out _, out _);
        var ids = await SeedAsync(tenant, 160);
        await WarmUpAsync(tenant, owner, ids[0]);
        var outcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        var (elapsed, latencies) = await RunAsync(16, 9, async (caller, i) =>
        {
            using var response = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{ids[1 + caller * 9 + i]}/preparation", fixture.MerchantToken(owner), ifMatch: "\"1\"");
            Count(outcomes, response.StatusCode);
        });
        Report("transition: start preparation, each caller on its own fulfillments", 16, 144, elapsed, latencies, outcomes);

        // Dispatch: set up 64 packed fulfillments with a shipment first (not measured).
        var packed = ids.Skip(1 + 144).Take(15).Append(ids[0]).ToList();
        foreach (var id in packed.Take(15))
        {
            await Send(owner, HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/preparation", "\"1\"");
            await Send(owner, HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/packing", "\"2\"");
            await Send(owner, HttpMethod.Put, $"{Base}{tenant}/fulfillments/{id}/shipment", "\"3\"", "{\"carrierName\":\"Example Post\",\"trackingReference\":\"EX123456789\"}");
        }

        var dispatchOutcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var (dispatchElapsed, dispatchLatencies) = await RunAsync(5, 3, async (caller, i) =>
        {
            using var response = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{packed[caller * 3 + i]}/dispatch", fixture.MerchantToken(owner), ifMatch: "\"4\"");
            Count(dispatchOutcomes, response.StatusCode);
        });
        Report("dispatch (a packed fulfillment with a registered shipment; writes the history row and an outbox row)", 5, 15, dispatchElapsed, dispatchLatencies, dispatchOutcomes);
    }

    [Fact]
    public async Task ConcurrentTransitions_OfOneFulfillment()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        var tenant = fixture.NewTenant(out var owner, out _, out _);
        var ids = await SeedAsync(tenant, 20);
        await WarmUpAsync(tenant, owner, ids[0]);
        const int Duplicates = 16;
        var outcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var latencies = new ConcurrentBag<double>();
        var started = Stopwatch.GetTimestamp();

        // Sixteen identical start-preparation requests with the same tag per fulfillment: one wins, the rest are repeats.
        foreach (var id in ids.Skip(1))
        {
            await Task.WhenAll(Enumerable.Range(0, Duplicates).Select(async _ =>
            {
                var began = Stopwatch.GetTimestamp();
                using var response = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/preparation", fixture.MerchantToken(owner), ifMatch: "\"1\"");
                latencies.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                Count(outcomes, response.StatusCode);
            }));
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        var transitions = await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM FulfillmentTransitions WHERE ToStatus = 'Preparing' AND FulfillmentId IN (SELECT Id FROM Fulfillments WHERE TenantId = @t)", ("@t", tenant));
        Assert.Equal(ids.Count - 1, transitions);
        Report($"{Duplicates} concurrent identical start-preparation requests per fulfillment, {ids.Count - 1} fulfillments (one history row each, asserted)", Duplicates, (ids.Count - 1) * Duplicates, elapsed, [.. latencies], outcomes);
    }

    [Fact]
    public async Task DuplicateOrderConfirmed_Overhead()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        var tenant = fixture.NewTenant(out _, out _, out _);
        var first = new List<double>();
        var duplicate = new List<double>();
        for (var i = 0; i < 100; i++)
        {
            var orderId = Guid.CreateVersion7();
            var confirmed = TestEvents.Confirmed(orderId, tenant);
            var began = Stopwatch.GetTimestamp();
            await TestEvents.ApplyAsync(fixture.Factory, confirmed);
            first.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            began = Stopwatch.GetTimestamp();
            await TestEvents.ApplyAsync(fixture.Factory, confirmed);
            duplicate.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
        }

        Report("OrderConfirmed applied through the inbox, first delivery (record + intake)", 1, first.Count, TimeSpan.FromMilliseconds(first.Sum()), first, null);
        Report("the same OrderConfirmed delivered again (the processed-event record answers)", 1, duplicate.Count, TimeSpan.FromMilliseconds(duplicate.Sum()), duplicate, null);
    }

    [Fact]
    public async Task TheConsumer_TheIntakeWorker_AndTheOutboxRelay_OnTheBroker()
    {
        RequireEnabled();
        fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        const int Count = 300;
        var tenant = fixture.NewTenant(out _, out _, out _);
        await using var topics = await Topics.CreateAsync();
        for (var i = 0; i < Count; i++)
        {
            var orderId = Guid.CreateVersion7();
            fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, tenant, $"customer-{i}"));
            var confirmed = TestEvents.Confirmed(orderId, tenant);
            await topics.Source.PublishAsync(tenant.ToString("D"), confirmed.ToJsonString(), TestEvents.Headers(confirmed));
        }

        var started = Stopwatch.GetTimestamp();
        var baseline = await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OrderIntakes");
        await using var host = FulfillmentKafkaHosts.Create(fixture, topics, workerEnabled: true, group: null);
        _ = host.Services;
        await Eventually.TrueAsync(async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OrderIntakes") >= baseline + Count, TimeSpan.FromMinutes(2), "the consumer applies the backlog");
        Report("inbox consumer applies a backlog of OrderConfirmed, 3 partitions (includes host start and group join)", 1, Count, Stopwatch.GetElapsedTime(started), [], null);

        await Eventually.TrueAsync(async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE TenantId = @t", ("@t", tenant)) >= Count, TimeSpan.FromMinutes(2), "the worker creates the fulfillments");
        Report("intake worker creates fulfillments from the backlog (stub Order, parallelism 4; includes the consumer phase)", 4, Count, Stopwatch.GetElapsedTime(started), [], null);

        await Eventually.TrueAsync(async () => await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages WHERE PublishedAt IS NULL") == 0, TimeSpan.FromMinutes(2), "the outbox drains");
        Report("outbox relay publishes the FulfillmentCreated events (includes everything before it)", 1, Count, Stopwatch.GetElapsedTime(started), [], null);
    }

    // ---- helpers ----

    /// <summary>Fulfillments created the production way: the confirmed fact, the stub snapshot and the worker cycles.</summary>
    private async Task<List<Guid>> SeedAsync(Guid tenant, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var orderId = Guid.CreateVersion7();
            fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, tenant, $"customer-{i}", lines: 3));
            await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Confirmed(orderId, tenant));
        }

        while (await fixture.RunIntakesAsync() > 0)
        {
        }

        var rows = await fixture.Database.RowsAsync("SELECT Id FROM Fulfillments WHERE TenantId = @t ORDER BY CreatedAt, Id", ("@t", tenant));
        Assert.Equal(count, rows.Count);
        return [.. rows.Select(row => (Guid)row["Id"]!)];
    }

    private async Task WarmUpAsync(Guid tenant, string owner, Guid id)
    {
        for (var i = 0; i < 5; i++)
        {
            using var response = await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{id}", fixture.MerchantToken(owner));
        }
    }

    private async Task Send(string subject, HttpMethod method, string path, string etag, string? json = null)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.MerchantToken(subject));
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string token, string? ifMatch = null)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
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

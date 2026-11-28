using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Infrastructure.Checkout;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Order.IntegrationTests.Measurements;

/// <summary>
/// Local measurements (PHASE_7_ORDER.md, measurements): opt-in with <c>EC_TEST_MEASURE=true</c>, never part of a normal
/// run. They report what one developer machine measured through the in-memory test server against the Compose SQL
/// Server (and Kafka for the messaging rows). <b>Cart, Catalog and Inventory are simulated</b> by in-process stubs that
/// answer at once, so the figures show Order's own cost (HTTP pipeline, SQL transactions, service tokens, JSON), not a
/// deployment's. They set no target and guarantee nothing. Results are appended to <c>EC_TEST_MEASURE_OUTPUT</c> when
/// set, and every run still asserts correctness.
/// </summary>
public sealed class OrderMeasurements : IAsyncLifetime
{
    private const string EnabledVariable = "EC_TEST_MEASURE";
    private const string OutputVariable = "EC_TEST_MEASURE_OUTPUT";

    private readonly OrderApiFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task OrderReads_AndHistoryPages()
    {
        RequireEnabled();
        var customer = OrderApiFixture.NewCustomer();
        var orders = new List<Guid>();
        for (var i = 0; i < 100; i++)
        {
            orders.Add((await Shop.Open(_fixture, customer: customer).CheckoutAsync(HttpStatusCode.Created)).GetProperty("id").GetGuid());
        }

        const int Callers = 16;
        const int PerCaller = 50;
        var (elapsed, latencies) = await RunAsync(Callers, PerCaller, async (caller, i) =>
        {
            using var response = await _fixture.SendAsync(customer, HttpMethod.Get, $"/api/v1/orders/{orders[(caller * PerCaller + i) % orders.Count]}");
            return response.StatusCode == HttpStatusCode.OK;
        });
        Report("order detail read (GET /api/v1/orders/{id})", Callers, Callers * PerCaller, elapsed, latencies);

        (elapsed, latencies) = await RunAsync(Callers, PerCaller, async (_, i) =>
        {
            using var response = await _fixture.SendAsync(customer, HttpMethod.Get, $"/api/v1/orders?page={(i % 5) + 1}&pageSize=20");
            return response.StatusCode == HttpStatusCode.OK;
        });
        Report("order history page of 20 (100 orders)", Callers, Callers * PerCaller, elapsed, latencies);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public async Task Checkouts_OfDifferentCustomers(int lines)
    {
        RequireEnabled();
        const int Callers = 16;
        const int PerCaller = 15;
        var prices = Enumerable.Range(0, lines).Select(line => 10.00m + line).ToArray();
        await Shop.Open(_fixture, prices).CheckoutAsync(HttpStatusCode.Created);
        var shops = Enumerable.Range(0, Callers * PerCaller).Select(_ => Shop.Open(_fixture, prices)).ToList();

        using var dependencies = new DependencyDurations();
        var (elapsed, latencies) = await RunAsync(Callers, PerCaller, async (caller, i) =>
        {
            using var response = await shops[(caller * PerCaller) + i].CheckoutAsync();
            return response.StatusCode == HttpStatusCode.Created;
        });

        Assert.Equal(Callers * PerCaller + 1, await _fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Orders WHERE Status = 'AwaitingPayment'"));
        Report($"checkout, {lines} line(s), distinct customers (simulated dependencies; {dependencies.Share(latencies.Sum())})", Callers, Callers * PerCaller, elapsed, latencies);
    }

    [Fact]
    public async Task ConcurrentCheckouts_OfOneCart_CreateOneOrder()
    {
        RequireEnabled();
        const int Callers = 16;
        await Shop.Open(_fixture).CheckoutAsync(HttpStatusCode.Created);
        var refused = 0;
        var rounds = 10;
        var all = new List<double>();
        var total = TimeSpan.Zero;
        for (var round = 0; round < rounds; round++)
        {
            var shop = Shop.Open(_fixture);
            var (elapsed, latencies) = await RunAsync(Callers, 1, async (_, _) =>
            {
                using var response = await shop.CheckoutAsync();
                if (response.StatusCode != HttpStatusCode.Created)
                {
                    Assert.True(response.StatusCode == HttpStatusCode.Conflict || response.StatusCode == HttpStatusCode.UnprocessableEntity, $"{response.StatusCode}");
                    Interlocked.Increment(ref refused);
                }

                return true;
            });
            Assert.Equal(1, await _fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM Orders WHERE CustomerSubject = '{shop.Customer}'"));
            all.AddRange(latencies);
            total += elapsed;
        }

        Assert.Equal(rounds * (Callers - 1), refused);
        Report($"concurrent checkouts of one cart, {rounds} rounds (one order each; refused: {refused})", Callers, rounds * Callers, total, all);
    }

    [Fact]
    public async Task SagaRecovery_OfPendingCheckouts()
    {
        RequireEnabled();
        const int Orders = 200;
        for (var i = 0; i < Orders; i++)
        {
            _fixture.Stubs.Inventory.FailNextCreate(StubFailure.Answer(HttpStatusCode.ServiceUnavailable));
            await Shop.Open(_fixture).CheckoutAsync(HttpStatusCode.Accepted);
        }

        await _fixture.Database.ExecuteAsync("UPDATE CheckoutSagas SET NextAttemptAt = DATEADD(SECOND, -1, SYSUTCDATETIME()), DueAt = DATEADD(SECOND, -1, SYSUTCDATETIME()), LeaseOwner = NULL, LeaseExpiresAt = NULL WHERE CompletedAt IS NULL");

        var services = _fixture.Factory.Services;
        var latencies = new List<double>();
        var started = Stopwatch.GetTimestamp();
        var claimed = await services.GetRequiredService<SagaClaimStore>().ClaimAsync("measure", Orders, TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);
        foreach (var orderId in claimed)
        {
            var began = Stopwatch.GetTimestamp();
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICheckoutStepRunner>().RunAsync(orderId, "measure", TestContext.Current.CancellationToken);
            latencies.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        Assert.Equal(Orders, claimed.Count);
        Assert.Equal(Orders, await _fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Orders WHERE Status = 'AwaitingPayment'"));
        Report("saga recovery of pending checkouts, one worker, sequential (claim + reserve + record)", 1, Orders, elapsed, latencies);
    }

    [Fact]
    public async Task TheOutboxRelay_DrainsABacklog()
    {
        RequireEnabled();
        await using var harness = await ConsumerHarness.CreateAsync(_fixture, "measure.outbox");
        await Shop.Open(_fixture).CheckoutAsync(HttpStatusCode.Created);
        const int Rows = 5_000;

        // A backlog of real envelopes, copied with new event IDs (the relay publishes bytes; it does not parse payloads).
        await _fixture.Database.ExecuteAsync($"UPDATE OutboxMessages SET Topic = '{harness.Events.Name}'");
        await _fixture.Database.ExecuteAsync(
            "INSERT INTO OutboxMessages (EventId, Topic, MessageKey, EventType, EventVersion, Envelope, OccurredAt) "
            + $"SELECT NEWID(), Topic, MessageKey, EventType, EventVersion, Envelope, OccurredAt FROM OutboxMessages CROSS JOIN (SELECT TOP ({Rows - 1}) 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS copies");

        var started = Stopwatch.GetTimestamp();
        await using var host = harness.Start();
        await Eventually.TrueAsync(async () => await _fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages WHERE PublishedAt IS NULL") == 0, TimeSpan.FromMinutes(10), "the backlog is drained");
        Report("outbox relay drain, one leader, sequential acknowledged publishing", 1, Rows, Stopwatch.GetElapsedTime(started), []);
    }

    [Fact]
    public async Task TheInboxConsumer_AppliesABacklog()
    {
        RequireEnabled();
        await using var harness = await ConsumerHarness.CreateAsync(_fixture, "measure.inbox");
        const int Messages = 2_000;
        var tenants = Enumerable.Range(0, 30).Select(_ => Guid.CreateVersion7()).ToArray();
        for (var i = 0; i < Messages; i++)
        {
            await harness.PublishAsync(TestEvents.TestFact(Guid.CreateVersion7(), 2, [2], $"fact-{i}", tenants[i % tenants.Length]));
        }

        var started = Stopwatch.GetTimestamp();
        await using var host = harness.Start([new TestFactHandler()]);
        await Eventually.TrueAsync(() => Task.FromResult(host.FinishedCount >= Messages), TimeSpan.FromMinutes(10), "the consumer finishes the backlog");
        var elapsed = Stopwatch.GetElapsedTime(started);

        Assert.Equal((Messages, 0), host.Outcomes());
        Report("inbox consumer, one instance, 3 partitions, record + effect per message (includes host start and group join)", 1, Messages, elapsed, []);
    }

    private static void RequireEnabled()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EnabledVariable), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip($"A local measurement: set {EnabledVariable}=true to run it.");
        }
    }

    private static async Task<(TimeSpan Elapsed, List<double> Latencies)> RunAsync(int callers, int perCaller, Func<int, int, Task<bool>> call)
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
                    Assert.True(await call(caller, i));
                    latencies.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                }
            },
            TestContext.Current.CancellationToken)));
        return (Stopwatch.GetElapsedTime(started), [.. latencies]);
    }

    private static void Report(string scenario, int concurrency, int operations, TimeSpan elapsed, List<double> latencies)
    {
        latencies.Sort();
        string Percentile(double p) => latencies.Count == 0 ? "-" : latencies[Math.Clamp((int)Math.Ceiling(p * latencies.Count) - 1, 0, latencies.Count - 1)].ToString("0.0", CultureInfo.InvariantCulture);
        var line = string.Create(
            CultureInfo.InvariantCulture,
            $"| {scenario} | {concurrency} | {operations} | {elapsed.TotalSeconds:0.00} s | {operations / elapsed.TotalSeconds:0.0}/s | {Percentile(0.5)} | {Percentile(0.95)} | {Percentile(0.99)} |");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable(OutputVariable) is { Length: > 0 } path)
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
    }

    /// <summary>The <c>order.dependency.duration</c> histogram per dependency while a measurement runs.</summary>
    private sealed class DependencyDurations : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentDictionary<string, double> _sums = new(StringComparer.Ordinal);

        public DependencyDurations()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "EnterpriseCommerce.Order" && instrument.Name == "order.dependency.duration")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            {
                var dependency = "unknown";
                foreach (var tag in tags)
                {
                    if (tag.Key == "dependency")
                    {
                        dependency = tag.Value?.ToString() ?? "unknown";
                    }
                }

                _sums.AddOrUpdate(dependency, value, (_, sum) => sum + value);
            });
            _listener.Start();
        }

        /// <summary>Each dependency's share of the summed request latency, for example "inventory 21%, cart 18%".</summary>
        public string Share(double totalMilliseconds) =>
            string.Join(", ", _sums.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => string.Create(CultureInfo.InvariantCulture, $"{pair.Key} {100 * pair.Value / totalMilliseconds:0.0}%")));

        public void Dispose() => _listener.Dispose();
    }
}

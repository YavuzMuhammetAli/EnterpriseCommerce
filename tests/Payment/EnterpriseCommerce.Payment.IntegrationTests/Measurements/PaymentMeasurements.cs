using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using EnterpriseCommerce.Payment.Application.Payments;
using EnterpriseCommerce.Payment.Application.Providers;
using EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Payment.IntegrationTests.Measurements;

/// <summary>
/// Local measurements (PHASE_8_PAYMENT.md, measurements): opt-in with <c>EC_TEST_MEASURE=true</c>, never part of a normal
/// run. They report what one developer machine measured through the in-memory test server against the Compose SQL Server
/// (and Kafka for the messaging rows). <b>The provider is the simulator</b>, whose ledger lives in the same database, so
/// the figures show Payment's own cost (HTTP pipeline, SQL transactions, leases, JSON) plus a local ledger write, not a
/// real provider's latency. Every outcome is counted, none is excluded: an answer that is not the expected one is
/// classified (business decline, unresolved, rejected, server error) and reported. They set no target and guarantee
/// nothing. Results are appended to <c>EC_TEST_MEASURE_OUTPUT</c> when set.
/// </summary>
public sealed class PaymentMeasurements : IAsyncLifetime
{
    private const string EnabledVariable = "EC_TEST_MEASURE";
    private const string OutputVariable = "EC_TEST_MEASURE_OUTPUT";

    private readonly PaymentApiFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Theory]
    [InlineData("sim-approve")]
    [InlineData("sim-decline")]
    [InlineData("sim-timeout-approve")]
    public async Task PaymentInitiation_WithItsInlineFirstAttempt(string method)
    {
        RequireEnabled();
        _fixture.RequireAvailable();
        await WarmUpAsync();
        const int Callers = 16;
        const int PerCaller = 20;

        var outcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var (elapsed, latencies) = await RunAsync(Callers, PerCaller, async (_, _) =>
        {
            using var response = await _fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), method));
            outcomes.AddOrUpdate(await ClassifyAsync(response), 1, (_, count) => count + 1);
        });

        Report($"create ({method}), inline first attempt", Callers, Callers * PerCaller, elapsed, latencies, outcomes);
    }

    [Fact]
    public async Task ConcurrentDuplicates_OfOneKey()
    {
        RequireEnabled();
        _fixture.RequireAvailable();
        await WarmUpAsync();
        const int Orders = 10;
        const int Duplicates = 20;

        var outcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var latencies = new ConcurrentBag<double>();
        var started = Stopwatch.GetTimestamp();
        var ids = new ConcurrentBag<Guid>();
        for (var order = 0; order < Orders; order++)
        {
            var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
            var key = $"order-{Guid.NewGuid():D}";
            await Task.WhenAll(Enumerable.Range(0, Duplicates).Select(async _ =>
            {
                var began = Stopwatch.GetTimestamp();
                using var response = await _fixture.CreateAsync(body, key);
                latencies.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                outcomes.AddOrUpdate(response.StatusCode == HttpStatusCode.Created ? "created" : response.StatusCode == HttpStatusCode.OK ? "replayed" : await ClassifyAsync(response), 1, (_, count) => count + 1);
                if (response.IsSuccessStatusCode)
                {
                    ids.Add((await PaymentApiFixture.ReadAsync(response)).GetProperty("id").GetGuid());
                }
            }));
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        foreach (var id in ids.Distinct())
        {
            Assert.Equal(1, (int)Assert.Single(await _fixture.LedgerAsync(id))["CallCount"]!);
        }

        Assert.Equal(Orders, ids.Distinct().Count());
        Report($"{Duplicates} concurrent duplicates of one key, {Orders} orders (one charge each, asserted)", Duplicates, Orders * Duplicates, elapsed, [.. latencies], outcomes);
    }

    [Fact]
    public async Task TheSimulatedProvider_ChargeAndQuery()
    {
        RequireEnabled();
        _fixture.RequireAvailable();
        await WarmUpAsync();
        var provider = _fixture.Factory.Services.GetRequiredService<IPaymentProvider>();
        const int Callers = 8;
        const int PerCaller = 50;
        var outcomes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        var (elapsed, latencies) = await RunAsync(Callers, PerCaller, async (_, _) =>
        {
            var answer = await provider.ChargeAsync(new ChargeRequest($"charge-{Guid.NewGuid():D}", 10m, "EUR", "sim-approve", "EC-0000000001"), TestContext.Current.CancellationToken);
            outcomes.AddOrUpdate(answer.Label, 1, (_, count) => count + 1);
        });
        Report("simulated provider charge (ledger insert, own connection)", Callers, Callers * PerCaller, elapsed, latencies, outcomes);
    }

    [Fact]
    public async Task Reconciliation_OfUnresolvedPayments()
    {
        RequireEnabled();
        _fixture.RequireAvailable();
        await WarmUpAsync();
        const int Count = 200;
        var ids = new List<Guid>();
        for (var i = 0; i < Count; i++)
        {
            ids.Add(await _fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer(), "sim-timeout-approve")));
        }

        await _fixture.Database.ExecuteAsync("UPDATE Payments SET NextAttemptAt = DATEADD(SECOND, -1, SYSUTCDATETIME()), LeaseOwner = NULL, LeaseExpiresAt = NULL WHERE Status = 'Unresolved'");
        var (elapsed, cycles) = await DrainAsync(() => _fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Payments WHERE Status = 'Unresolved'"));

        Assert.Equal(Count, await _fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM Payments WHERE Status = 'Succeeded' AND Id IN ({string.Join(",", ids.Select(id => $"'{id}'"))})"));
        Report($"reconciliation of unresolved charges by query (worker cycles of 20, parallelism 4; {cycles} cycles)", 4, Count, elapsed, [], null);
    }

    [Fact]
    public async Task Refunds_OfClosedOrders()
    {
        RequireEnabled();
        _fixture.RequireAvailable();
        await WarmUpAsync();
        const int Count = 200;
        var orders = new List<Guid>();
        for (var i = 0; i < Count; i++)
        {
            var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());
            await _fixture.CreatePaymentAsync(body);
            orders.Add((Guid)body["orderId"]!);
        }

        var latencies = new List<double>();
        foreach (var order in orders)
        {
            var began = Stopwatch.GetTimestamp();
            await TestEvents.ApplyAsync(_fixture.Factory, TestEvents.Closed("OrderExpired", order));
            latencies.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
        }

        Report("closure applied through the inbox (record + refund start)", 1, Count, TimeSpan.FromMilliseconds(latencies.Sum()), latencies, null);
        var (elapsed, cycles) = await DrainAsync(() => _fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Payments WHERE Status = 'RefundPending'"));
        Assert.Equal(0, await _fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Payments WHERE Status = 'RefundPending'"));
        Report($"refunds sent and settled (worker cycles of 20, parallelism 4; {cycles} cycles)", 4, Count, elapsed, [], null);
    }

    [Fact]
    public async Task TheOutboxRelay_AndTheConsumer_OnTheBroker()
    {
        RequireEnabled();
        _fixture.RequireAvailable();
        KafkaTestEnvironment.RequireAvailable();
        const int Count = 300;
        for (var i = 0; i < Count; i++)
        {
            await _fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer()));
        }

        await using var events = await KafkaTestEnvironment.CreateTopicAsync("measure-payment-events");
        await using var source = await KafkaTestEnvironment.CreateTopicAsync("measure-order-events");
        await using var deadLetters = await KafkaTestEnvironment.CreateTopicAsync("measure-dlt");
        var closures = Enumerable.Range(0, Count).Select(_ => TestEvents.Closed("OrderCancelled", Guid.CreateVersion7())).ToList();
        foreach (var closure in closures)
        {
            await source.PublishAsync(TestEvents.Merchant.ToString("D"), closure.ToJsonString(), TestEvents.Headers(closure));
        }

        var started = Stopwatch.GetTimestamp();
        await using var host = _fixture.CreateFactory(builder =>
        {
            builder.UseSetting("Payment:Kafka:BootstrapServers", KafkaTestEnvironment.BootstrapServers);
            builder.UseSetting("Payment:Outbox:Topic", events.Name);
            builder.UseSetting("Payment:Outbox:PollInterval", "00:00:00.100");
            builder.UseSetting("Payment:Consumer:Topic", source.Name);
            builder.UseSetting("Payment:Consumer:GroupId", $"test.payment.measure.{Guid.NewGuid():N}");
            builder.UseSetting("Payment:Consumer:DeadLetterTopic", deadLetters.Name);
        });
        _ = host.Services;
        await Eventually.TrueAsync(async () => await _fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages WHERE PublishedAt IS NULL") == 0, TimeSpan.FromMinutes(2), "the outbox drains");
        var relayed = Stopwatch.GetElapsedTime(started);
        Report("outbox relay drains a backlog to Kafka (includes host start)", 1, Count, relayed, [], null);
        await Eventually.TrueAsync(async () => await _fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OrderClosures") >= Count, TimeSpan.FromMinutes(2), "the consumer applies the backlog");
        Report("inbox consumer applies a backlog of closures, 3 partitions (includes host start and group join)", 1, Count, Stopwatch.GetElapsedTime(started), [], null);
    }

    private async Task WarmUpAsync()
    {
        for (var i = 0; i < 5; i++)
        {
            using var response = await _fixture.CreateAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer()));
        }
    }

    /// <summary>Runs worker cycles (claim 20, 4 in parallel) until <paramref name="remaining"/> reaches 0.</summary>
    private async Task<(TimeSpan Elapsed, int Cycles)> DrainAsync(Func<Task<int>> remaining)
    {
        var started = Stopwatch.GetTimestamp();
        var cycles = 0;
        while (await remaining() > 0 && cycles < 10_000)
        {
            cycles++;
            var claimed = await _fixture.ClaimAsync("measure-worker", 20);
            await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (id, _) =>
            {
                await using var scope = _fixture.Factory.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IPaymentStepRunner>().RunAsync(id, "measure-worker", TestContext.Current.CancellationToken);
            });
            await _fixture.Database.ExecuteAsync("UPDATE Payments SET NextAttemptAt = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE NextAttemptAt IS NOT NULL AND LeaseOwner IS NULL");
        }

        return (Stopwatch.GetElapsedTime(started), cycles);
    }

    /// <summary>The outcome class of a create answer: the payment's public status, or why there is none.</summary>
    private static async Task<string> ClassifyAsync(HttpResponseMessage response) => response.StatusCode switch
    {
        HttpStatusCode.Created or HttpStatusCode.OK => (await PaymentApiFixture.ReadAsync(response)).GetProperty("status").GetString() switch
        {
            "Succeeded" => "succeeded",
            "Failed" => "declined",
            "Processing" => "processing_or_unresolved",
            var other => other ?? "unknown",
        },
        HttpStatusCode.ServiceUnavailable => "unavailable_503",
        HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest => $"rejected_{(int)response.StatusCode}",
        var status => $"error_{(int)status}",
    };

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
        var classes = outcomes is null ? "-" : string.Join(", ", outcomes.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key} {pair.Value}"));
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

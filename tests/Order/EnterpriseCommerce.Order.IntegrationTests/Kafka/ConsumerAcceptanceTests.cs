using System.Text;
using System.Text.Json.Nodes;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using EnterpriseCommerce.Order.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Order.IntegrationTests.Kafka;

/// <summary>
/// The consumer acceptance tests C1 to C6 of PHASE_3_S4_EVENT_FLOW.md section 8, bound to the first consumer by
/// ADR-023 section 7 and ADR-033 section 4, on a real broker and Order's real database. The producer side is a test
/// producer writing committed-contract envelopes of a synthetic fact with a breaking v2 (<see cref="TestFactHandler"/>).
/// Every scenario with two versions of one fact runs in both arrival orders against fresh state (its own topic and
/// group), and both runs must end with the same projection, the same record and the same counts.
/// </summary>
/// <remarks>
/// C5d (preference change, then rebuild) is not applicable to Order: its effects are business transitions of orders, not
/// a projection that can be deleted and rebuilt; ADR-033 section 4 records this.
/// </remarks>
public sealed class ConsumerAcceptanceTests(OrderApiFixture fixture) : IClassFixture<OrderApiFixture>
{
    private const string Fact = TestFactHandler.DefaultEventType;

    public static TheoryData<string, int[], int, int> DualPublished() => new()
    {
        { "C1", [1], 1, 1 },
        { "C2", [2], 2, 2 },
        { "C3a", [1, 2], 2, 2 },
        { "C3b", [1, 2], 1, 1 },
    };

    [Theory]
    [MemberData(nameof(DualPublished))]
    public async Task ADualPublishedFact_IsAppliedOnce_FromTheSelectedVersion_InBothArrivalOrders(string scenario, int[] supported, int preferred, int expected)
    {
        var forward = await RunFreshAsync($"{scenario.ToLowerInvariant()}.forward", (supported, preferred), (1, [1, 2]), (2, [1, 2]));
        var backward = await RunFreshAsync($"{scenario.ToLowerInvariant()}.backward", (supported, preferred), (2, [1, 2]), (1, [1, 2]));

        foreach (var run in new[] { forward, backward })
        {
            Assert.Equal([expected], run.RecordVersions);
            Assert.Equal((expected, "fact"), run.Projection);
            Assert.Equal((1, 1, 0), run.Counts);
        }

        Assert.Equal(forward with { FactId = Guid.Empty }, backward with { FactId = Guid.Empty });
    }

    [Fact]
    public async Task C3c_AFactPublishedOnlyInTheNonPreferredVersion_FallsBackToIt()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "c3c");
        var (v1Only, v2Only) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await harness.PublishAsync(TestEvents.TestFact(v1Only, 1, [1], "only-v1"));
        await harness.PublishAsync(TestEvents.TestFact(v2Only, 2, [2], "only-v2"));

        await using var host = Start(harness, [1, 2], 2);
        await host.WaitFinishedAsync(2);

        Assert.Equal((1, "only-v1"), await harness.ProjectionAsync(v1Only));
        Assert.Equal((2, "only-v2"), await harness.ProjectionAsync(v2Only));
        Assert.Equal((2, 0, 0), host.Counts());
    }

    [Fact]
    public async Task C3d_AnEventVersionMissingFromPublishedVersions_IsDeadLetteredAsMalformed()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "c3d");
        var factId = Guid.CreateVersion7();
        await harness.PublishAsync(TestEvents.TestFact(factId, 2, [1], "inconsistent"));

        await using var host = Start(harness, [1, 2], 2);
        await host.WaitFinishedAsync(1);

        var letter = Assert.Single(harness.DeadLetters.ReadUntil(messages => messages.Count >= 1, ConsumerHarness.Deadline));
        Assert.Equal("version-not-published", Encoding.UTF8.GetString(letter.Message.Headers.GetLastBytes(KafkaInboxConsumer<OrderDbContext>.ReasonHeader)));
        Assert.Empty(await harness.RecordsAsync());
        Assert.Null(await harness.ProjectionAsync(factId));
    }

    [Fact]
    public async Task C4a_TheSelectedVersionDeliveredTwice_IsAppliedOnce()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "c4a");
        var factId = Guid.CreateVersion7();
        await harness.PublishAsync(TestEvents.TestFact(factId, 2, [1, 2], "fact"));
        await harness.PublishAsync(TestEvents.TestFact(factId, 2, [1, 2], "fact"));

        await using var host = Start(harness, [1, 2], 2);
        await host.WaitFinishedAsync(2);

        Assert.Equal((1, 0, 1), host.Counts());
        Assert.Equal([(factId, Fact, 2)], await harness.RecordsAsync());
    }

    [Fact]
    public async Task C4a_ConcurrentInstancesApplyingOneFact_ApplyItOnce_TheOthersRollBackAsDuplicates()
    {
        // Two consumer instances during a rebalance meet in the inbox's transaction: the primary key decides.
        fixture.RequireAvailable();
        await fixture.Database.ExecuteAsync(TestFactHandler.CreateTableSql);
        var store = fixture.Factory.Services.GetRequiredService<SqlInboxStore<OrderDbContext>>();
        var handler = new TestFactHandler();
        var factId = Guid.CreateVersion7();
        var fact = new ConsumedFact(Read(TestEvents.TestFact(factId, 2, [1, 2], "raced")), $"test.order.race.{Guid.NewGuid():N}");

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.ApplyAsync(fact, handler, TestContext.Current.CancellationToken))));

        Assert.Equal(1, results.Count(result => result.Result == InboxResult.Applied));
        Assert.Equal(7, results.Count(result => result.Result == InboxResult.Duplicate));
        Assert.Equal(1, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM {TestFactHandler.ProjectionTable} WHERE FactId = '{factId}'"));
    }

    [Fact]
    public async Task C4b_TheNotSelectedVersionDeliveredBeforeAndAfter_IsSkippedEveryTime()
    {
        var forward = await RunFreshAsync("c4b.forward", ([1, 2], 2), (1, [1, 2]), (2, [1, 2]), (1, [1, 2]));
        var backward = await RunFreshAsync("c4b.backward", ([1, 2], 2), (1, [1, 2]), (1, [1, 2]), (2, [1, 2]));

        foreach (var run in new[] { forward, backward })
        {
            Assert.Equal([2], run.RecordVersions);
            Assert.Equal((1, 2, 0), run.Counts);
        }

        Assert.Equal(forward.Projection, backward.Projection);
    }

    [Theory]
    [MemberData(nameof(DualPublished))]
    public async Task C4c_ARedeliveryAfterACrash_IsSkipped_AndTheRecordKeepsItsVersion(string scenario, int[] supported, int preferred, int expected)
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, $"c4c.{scenario.ToLowerInvariant()}");
        var factId = Guid.CreateVersion7();
        await harness.PublishAsync(TestEvents.TestFact(factId, 1, [1, 2], "fact"));
        await harness.PublishAsync(TestEvents.TestFact(factId, 2, [1, 2], "fact"));
        await using (var before = Start(harness, supported, preferred))
        {
            await before.WaitFinishedAsync(2);
        }

        // The effects committed, the offsets did not: the restarted consumer receives both messages again.
        await KafkaTestEnvironment.ResetToEarliestAsync(harness.GroupId, harness.Source);
        await using var after = Start(harness, supported, preferred);
        await after.WaitFinishedAsync(2);

        Assert.Equal((0, 1, 1), after.Counts());
        Assert.Equal([(factId, Fact, expected)], await harness.RecordsAsync());
        Assert.Equal((expected, "fact"), await harness.ProjectionAsync(factId));
    }

    [Fact]
    public async Task C5a_AReplayAfterAddingV2_AppliesOnlyTheFactsWithoutARecord()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "c5a");
        var (dual, v2Only) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await harness.PublishAsync(TestEvents.TestFact(dual, 1, [1, 2], "dual"));
        await harness.PublishAsync(TestEvents.TestFact(dual, 2, [1, 2], "dual"));
        await harness.PublishAsync(TestEvents.TestFact(v2Only, 2, [2], "v2-only"));
        await using (var before = Start(harness, [1], 1))
        {
            await before.WaitFinishedAsync(3);
            Assert.Equal(1, before.Count(ConsumerHost.UnsupportedVersion));
        }

        await KafkaTestEnvironment.ResetToEarliestAsync(harness.GroupId, harness.Source);
        await using var upgraded = Start(harness, [1, 2], 2);
        await upgraded.WaitFinishedAsync(3);

        Assert.Equal((1, "dual"), await harness.ProjectionAsync(dual));
        Assert.Equal((2, "v2-only"), await harness.ProjectionAsync(v2Only));
        Assert.Equal([(dual, Fact, 1), (v2Only, Fact, 2)], await harness.RecordsAsync());
        Assert.Equal((1, 1, 1), upgraded.Counts());
    }

    [Fact]
    public async Task C5b_AReplayAfterAddingV1_AppliesTheV1OnlyFact_AndSkipsTheDualPublishedOne()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "c5b");
        var (v1Only, dual) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await harness.PublishAsync(TestEvents.TestFact(v1Only, 1, [1], "v1-only"));
        await harness.PublishAsync(TestEvents.TestFact(dual, 1, [1, 2], "dual"));
        await harness.PublishAsync(TestEvents.TestFact(dual, 2, [1, 2], "dual"));
        await using (var before = Start(harness, [2], 2))
        {
            await before.WaitFinishedAsync(3);
        }

        await KafkaTestEnvironment.ResetToEarliestAsync(harness.GroupId, harness.Source);
        await using var upgraded = Start(harness, [1, 2], 2);
        await upgraded.WaitFinishedAsync(3);

        Assert.Equal((1, "v1-only"), await harness.ProjectionAsync(v1Only));
        Assert.Equal((2, "dual"), await harness.ProjectionAsync(dual));
        Assert.Equal([(dual, Fact, 2), (v1Only, Fact, 1)], await harness.RecordsAsync());
        Assert.Equal((1, 1, 1), upgraded.Counts());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C5c_APreferenceChangeWithASplitPair_NeedsTheGapReplay(bool replay)
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, $"c5c.{(replay ? "replay" : "no-replay")}");
        var (earlier, split) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await harness.PublishAsync(TestEvents.TestFact(earlier, 1, [1, 2], "earlier"));
        await harness.PublishAsync(TestEvents.TestFact(earlier, 2, [1, 2], "earlier"));
        await harness.PublishAsync(TestEvents.TestFact(split, 1, [1, 2], "split"));
        await using (var before = Start(harness, [1, 2], 2))
        {
            // The split fact's v1 is skipped under p = 2; the consumer stops before its v2 arrives.
            await before.WaitFinishedAsync(3);
        }

        await harness.PublishAsync(TestEvents.TestFact(split, 2, [1, 2], "split"));
        if (replay)
        {
            await KafkaTestEnvironment.ResetToEarliestAsync(harness.GroupId, harness.Source);
        }

        await using var changed = Start(harness, [1, 2], 1);
        await changed.WaitFinishedAsync(replay ? 4 : 1);

        Assert.Equal((2, "earlier"), await harness.ProjectionAsync(earlier));
        if (replay)
        {
            // Replayed from before the switch: the split fact is applied once, from v1; the earlier fact deduplicates.
            Assert.Equal((1, "split"), await harness.ProjectionAsync(split));
            Assert.Equal([(earlier, Fact, 2), (split, Fact, 1)], await harness.RecordsAsync());
            Assert.Equal((1, 2, 1), changed.Counts());
        }
        else
        {
            // The documented hazard (ORDER_OPERATIONS.md): without the replay the split fact is applied from neither.
            Assert.Null(await harness.ProjectionAsync(split));
            Assert.Equal([(earlier, Fact, 2)], await harness.RecordsAsync());
        }
    }

    [Fact]
    public async Task C5e_TheCleanupNeverRemovesRecordsYoungerThanTheRetention_AndARemovedRecordLetsAReplayApplyAgain()
    {
        fixture.RequireAvailable();
        var store = fixture.Factory.Services.GetRequiredService<SqlInboxStore<OrderDbContext>>();
        var consumer = $"test.order.retention.{Guid.NewGuid():N}";
        var handler = new CountingHandler();
        var (old, young) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        foreach (var factId in new[] { old, young })
        {
            Assert.Equal(InboxResult.Applied, (await store.ApplyAsync(new ConsumedFact(Read(TestEvents.TestFact(factId, 2, [2], "kept")), consumer), handler, TestContext.Current.CancellationToken)).Result);
        }

        // The shortest allowed retention is the topic's 7 days plus a replay day.
        var retention = TimeSpan.FromDays(8);
        await fixture.Database.ExecuteAsync($"UPDATE ProcessedEvents SET ProcessedAt = DATEADD(HOUR, -{(8 * 24) + 1}, ProcessedAt) WHERE Consumer = '{consumer}' AND EventId = '{old}'");
        await fixture.Database.ExecuteAsync($"UPDATE ProcessedEvents SET ProcessedAt = DATEADD(HOUR, -{(8 * 24) - 1}, ProcessedAt) WHERE Consumer = '{consumer}' AND EventId = '{young}'");
        Assert.NotEmpty(new InboxConsumerOptions { Topic = "t", GroupId = "g", ProcessedEventRetention = TimeSpan.FromDays(7) }.Validate());

        Assert.Equal(1, await store.CleanupAsync(consumer, retention, 100, TestContext.Current.CancellationToken));
        Assert.Equal([young], await RecordIdsAsync(consumer));

        // The hazard: a replay reaching the cleaned-up fact applies it a second time; the young one is still refused.
        Assert.Equal(InboxResult.Applied, (await store.ApplyAsync(new ConsumedFact(Read(TestEvents.TestFact(old, 2, [2], "kept")), consumer), handler, TestContext.Current.CancellationToken)).Result);
        Assert.Equal(InboxResult.Duplicate, (await store.ApplyAsync(new ConsumedFact(Read(TestEvents.TestFact(young, 2, [2], "kept")), consumer), handler, TestContext.Current.CancellationToken)).Result);
        Assert.Equal(3, handler.Applied);
    }

    [Fact]
    public async Task C6_AnUnsupportedEventType_IsAcknowledgedWithoutARecord_ThenAppliedOnReplayOnceSupported()
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, "c6");
        var (other, known) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await harness.PublishAsync(TestEvents.TestFact(other, 1, [1], "added-later", eventType: "TestFactAmended"));
        await harness.PublishAsync(TestEvents.TestFact(known, 2, [2], "known"));
        await using (var before = Start(harness, [1, 2], 2))
        {
            await before.WaitFinishedAsync(2);
            Assert.Equal(1, before.Count(ConsumerHost.UnsupportedType));
        }

        Assert.Equal([(known, Fact, 2)], await harness.RecordsAsync());

        await KafkaTestEnvironment.ResetToEarliestAsync(harness.GroupId, harness.Source);
        await using var upgraded = harness.Start([new TestFactHandler(), new TestFactHandler("TestFactAmended")]);
        await upgraded.WaitFinishedAsync(2);

        Assert.Equal((1, "added-later"), await harness.ProjectionAsync(other));
        Assert.Equal((1, 0, 1), upgraded.Counts());
        Assert.Contains((other, "TestFactAmended", 1), await harness.RecordsAsync());
    }

    /// <summary>One arrival order of one fact against fresh state: its own topic, group and host.</summary>
    private async Task<Run> RunFreshAsync(string purpose, (int[] Supported, int Preferred) declaration, params (int Version, int[] Published)[] messages)
    {
        await using var harness = await ConsumerHarness.CreateAsync(fixture, purpose);
        var factId = Guid.CreateVersion7();
        foreach (var (version, published) in messages)
        {
            await harness.PublishAsync(TestEvents.TestFact(factId, version, published, "fact"));
        }

        await using var host = Start(harness, declaration.Supported, declaration.Preferred);
        await host.WaitFinishedAsync(messages.Length);
        var records = await harness.RecordsAsync();
        Assert.All(records, record => Assert.Equal((factId, Fact), (record.EventId, record.EventType)));
        return new Run(factId, [.. records.Select(record => record.EventVersion)], await harness.ProjectionAsync(factId), host.Counts());
    }

    private static ConsumerHost Start(ConsumerHarness harness, int[] supported, int preferred) =>
        harness.Start([new TestFactHandler()], new Dictionary<string, (int[], int)> { [Fact] = (supported, preferred) });

    private static ReceivedEnvelope Read(JsonObject envelope)
    {
        Assert.True(EnvelopeReader.TryRead(Encoding.UTF8.GetBytes(envelope.ToJsonString()), new Dictionary<string, string>(), out var read, out var failure), failure);
        return read!;
    }

    private async Task<List<Guid>> RecordIdsAsync(string consumer)
    {
        var count = await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM ProcessedEvents WHERE Consumer = '{consumer}'");
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            ids.Add(await fixture.Database.ScalarAsync<Guid>($"SELECT EventId FROM ProcessedEvents WHERE Consumer = '{consumer}' ORDER BY EventId OFFSET {i} ROWS FETCH NEXT 1 ROWS ONLY"));
        }

        return ids;
    }

    private sealed record Run(Guid FactId, IReadOnlyList<int> RecordVersions, (int AppliedVersion, string Value)? Projection, (int Applied, int NotSelected, int Duplicate) Counts)
    {
        public bool Equals(Run? other) =>
            other is not null && FactId == other.FactId && RecordVersions.SequenceEqual(other.RecordVersions) && Projection == other.Projection && Counts == other.Counts;

        public override int GetHashCode() => HashCode.Combine(FactId, Projection, Counts);
    }

    /// <summary>A handler whose effect is a counter: it can apply one fact more than once, which shows the hazard.</summary>
    private sealed class CountingHandler : IIntegrationEventHandler<OrderDbContext>
    {
        private int _applied;

        public int Applied => Volatile.Read(ref _applied);

        public string Producer => TestFactHandler.TestProducer;

        public string EventType => Fact;

        public IReadOnlySet<int> ImplementedVersions { get; } = new HashSet<int> { 1, 2 };

        public int DefaultPreferredVersion => 2;

        public string? Validate(ReceivedEnvelope envelope, int version) => null;

        public Task<string> ApplyAsync(OrderDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _applied);
            return Task.FromResult("counted");
        }
    }
}

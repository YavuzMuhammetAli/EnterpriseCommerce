using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Intakes;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Intakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Application;

public sealed class IntakeProcessorTests
{
    private static readonly Guid EventId = Guid.Parse("0193c0a0-3333-7000-8000-00000000000c");

    private readonly FakeStore _store = new();
    private readonly FakeWriteGate _gate;
    private readonly FakeSnapshotClient _client = new();
    private readonly IntakeProcessor _processor;

    public IntakeProcessorTests()
    {
        _gate = new FakeWriteGate(_store);
        _processor = new IntakeProcessor(_client, _gate, NullLogger<IntakeProcessor>.Instance, () => 0.5);
    }

    private OrderIntake SeedAwaiting()
    {
        var intake = OrderIntake.Await(TestData.OrderId, TestData.TenantId, "EC-0000000042", EventId, "corr-intake", TestData.T0);
        _store.Intakes.Add(intake);
        return intake;
    }

    private static ClaimedIntake Claim(OrderIntake intake) =>
        new(intake.OrderId, intake.TenantId, intake.ConfirmedEventId!.Value, intake.CorrelationId, intake.Attempts);

    private static OrderSnapshotData Data(
        Guid? orderId = null,
        Guid? tenantId = null,
        IReadOnlyList<SnapshotLine>? lines = null,
        string? currency = "EUR") =>
        new(orderId ?? TestData.OrderId, tenantId ?? TestData.TenantId, "EC-0000000042", TestData.Customer, currency, TestData.T0, lines ?? [TestData.Line(1), TestData.Line(2)]);

    [Fact]
    public async Task AValidSnapshot_CreatesTheFulfillmentAndFulfillsTheIntakeInOneTransaction()
    {
        var intake = SeedAwaiting();
        _client.Answer = new SnapshotAnswer(SnapshotAnswerKind.Found, Data());

        var outcome = await _processor.ProcessAsync(Claim(intake), TestContext.Current.CancellationToken);

        Assert.Equal(IntakeOutcome.Fulfilled, outcome);
        Assert.Equal(IntakeState.Fulfilled, intake.State);
        var fulfillment = Assert.Single(_store.Fulfillments);
        Assert.Equal(FulfillmentStatus.Pending, fulfillment.Status);
        Assert.Equal(TestData.Customer, fulfillment.CustomerSubject);
        Assert.Equal(2, fulfillment.Lines.Count);
        Assert.IsType<FulfillmentCreated>(Assert.Single(fulfillment.DomainEvents));
        Assert.Equal(1, _gate.Commits);
        Assert.Equal(new MessageMetadata("corr-intake", EventId.ToString()), _gate.Metadata);
        Assert.Equal((TestData.OrderId, "corr-intake"), Assert.Single(_client.Requests));
    }

    [Fact]
    public async Task TheSnapshotIsFetchedOutsideAnyTransaction()
    {
        var intake = SeedAwaiting();
        _client.Answer = new SnapshotAnswer(SnapshotAnswerKind.Found, Data());
        var executionsAtCall = -1;
        _client.BeforeAnswer = () =>
        {
            executionsAtCall = _gate.Executions;
            return Task.CompletedTask;
        };

        await _processor.ProcessAsync(Claim(intake), TestContext.Current.CancellationToken);

        Assert.Equal(0, executionsAtCall);
    }

    [Fact]
    public async Task AClosureThatArrivesWhileTheSnapshotIsFetched_Wins_AndTheSnapshotIsDiscarded()
    {
        var intake = SeedAwaiting();
        _client.Answer = new SnapshotAnswer(SnapshotAnswerKind.Found, Data());
        _client.BeforeAnswer = () =>
        {
            intake.Close(TestData.T0.AddSeconds(1));
            return Task.CompletedTask;
        };

        var outcome = await _processor.ProcessAsync(Claim(intake), TestContext.Current.CancellationToken);

        Assert.Equal(IntakeOutcome.Discarded, outcome);
        Assert.Equal(IntakeState.Closed, intake.State);
        Assert.Empty(_store.Fulfillments);
        Assert.Equal(0, _gate.Commits);
    }

    [Theory]
    [InlineData(IntakeState.Fulfilled)]
    [InlineData(IntakeState.Closed)]
    [InlineData(IntakeState.Rejected)]
    public async Task AnIntakeThatIsNoLongerAwaiting_DiscardsEveryAnswer(IntakeState state)
    {
        var intake = SeedAwaiting();
        var claim = Claim(intake);
        switch (state)
        {
            case IntakeState.Fulfilled: intake.MarkFulfilled(TestData.T0); break;
            case IntakeState.Closed: intake.Close(TestData.T0); break;
            default: intake.Reject("x", TestData.T0); break;
        }

        foreach (var answer in new[]
        {
            new SnapshotAnswer(SnapshotAnswerKind.Found, Data()),
            new SnapshotAnswer(SnapshotAnswerKind.NotFound),
            new SnapshotAnswer(SnapshotAnswerKind.NotConfirmed),
            new SnapshotAnswer(SnapshotAnswerKind.Unavailable),
        })
        {
            _client.Answer = answer;
            Assert.Equal(IntakeOutcome.Discarded, await _processor.ProcessAsync(claim, TestContext.Current.CancellationToken));
        }

        Assert.Equal(state, intake.State);
        Assert.Empty(_store.Fulfillments);
    }

    [Fact]
    public async Task AnIntakeWithoutARow_DiscardsTheResult()
    {
        _client.Answer = new SnapshotAnswer(SnapshotAnswerKind.Found, Data());

        var outcome = await _processor.ProcessAsync(new ClaimedIntake(TestData.OrderId, TestData.TenantId, EventId, "c", 0), TestContext.Current.CancellationToken);

        Assert.Equal(IntakeOutcome.Discarded, outcome);
        Assert.Empty(_store.Fulfillments);
    }

    [Theory]
    [InlineData(SnapshotAnswerKind.NotFound, "order_not_found")]
    [InlineData(SnapshotAnswerKind.NotConfirmed, "order_not_confirmed")]
    public async Task ANotFoundOrNotConfirmedAnswer_RejectsTheIntake(SnapshotAnswerKind kind, string code)
    {
        var intake = SeedAwaiting();
        _client.Answer = new SnapshotAnswer(kind);

        var outcome = await _processor.ProcessAsync(Claim(intake), TestContext.Current.CancellationToken);

        Assert.Equal(IntakeOutcome.Rejected, outcome);
        Assert.Equal(IntakeState.Rejected, intake.State);
        Assert.Equal(code, intake.LastError);
        Assert.Empty(_store.Fulfillments);
    }

    [Fact]
    public async Task ASnapshotOfAnotherTenant_RejectsTheIntake_AndCreatesNothing()
    {
        var intake = SeedAwaiting();
        _client.Answer = new SnapshotAnswer(SnapshotAnswerKind.Found, Data(tenantId: TestData.OtherTenantId));

        var outcome = await _processor.ProcessAsync(Claim(intake), TestContext.Current.CancellationToken);

        Assert.Equal(IntakeOutcome.Rejected, outcome);
        Assert.Equal("tenant_mismatch", intake.LastError);
        Assert.Empty(_store.Fulfillments);
    }

    [Fact]
    public async Task ASnapshotOfAnotherOrder_RejectsTheIntake()
    {
        var intake = SeedAwaiting();
        _client.Answer = new SnapshotAnswer(SnapshotAnswerKind.Found, Data(orderId: Guid.NewGuid()));

        var outcome = await _processor.ProcessAsync(Claim(intake), TestContext.Current.CancellationToken);

        Assert.Equal(IntakeOutcome.Rejected, outcome);
        Assert.Equal("order_mismatch", intake.LastError);
    }

    public static TheoryData<string, OrderSnapshotData?> InvalidSnapshots() => new()
    {
        { "no lines", new OrderSnapshotData(TestData.OrderId, TestData.TenantId, "EC-0000000042", TestData.Customer, "EUR", TestData.T0, []) },
        { "null lines", new OrderSnapshotData(TestData.OrderId, TestData.TenantId, "EC-0000000042", TestData.Customer, "EUR", TestData.T0, null) },
        { "51 lines", new OrderSnapshotData(TestData.OrderId, TestData.TenantId, "EC-0000000042", TestData.Customer, "EUR", TestData.T0, [.. Enumerable.Range(1, 51).Select(n => TestData.Line(n))]) },
        { "quantity over the limit", new OrderSnapshotData(TestData.OrderId, TestData.TenantId, "EC-0000000042", TestData.Customer, "EUR", TestData.T0, [TestData.Line(1, 100)]) },
        { "unsupported currency", new OrderSnapshotData(TestData.OrderId, TestData.TenantId, "EC-0000000042", TestData.Customer, "JPY", TestData.T0, [TestData.Line()]) },
        { "no subject", new OrderSnapshotData(TestData.OrderId, TestData.TenantId, "EC-0000000042", null, "EUR", TestData.T0, [TestData.Line()]) },
        { "no snapshot body", null },
    };

    [Theory]
    [MemberData(nameof(InvalidSnapshots))]
    public async Task AnInvalidSnapshot_RejectsTheIntake(string reason, OrderSnapshotData? data)
    {
        var intake = SeedAwaiting();
        _client.Answer = new SnapshotAnswer(SnapshotAnswerKind.Found, data);

        var outcome = await _processor.ProcessAsync(Claim(intake), TestContext.Current.CancellationToken);

        Assert.True(outcome == IntakeOutcome.Rejected, reason);
        Assert.Equal("invalid_snapshot", intake.LastError);
        Assert.Empty(_store.Fulfillments);
    }

    [Fact]
    public async Task NoUsableAnswer_CountsTheAttemptAndSchedulesTheNextWithBackoff_Forever()
    {
        var intake = SeedAwaiting();
        _client.Answer = new SnapshotAnswer(SnapshotAnswerKind.Unavailable);

        for (var attempt = 1; attempt <= 12; attempt++)
        {
            var outcome = await _processor.ProcessAsync(Claim(intake), TestContext.Current.CancellationToken);

            Assert.Equal(IntakeOutcome.Retry, outcome);
            Assert.Equal(IntakeState.AwaitingSnapshot, intake.State);
            Assert.Equal(attempt, intake.Attempts);
            Assert.Equal(_gate.Now + IntakeBackoff.Delay(attempt, 0.5), intake.NextAttemptAt);
        }

        Assert.Equal(TimeSpan.FromMinutes(5), intake.NextAttemptAt - _gate.Now);
        Assert.Empty(_store.Fulfillments);
    }
}

public sealed class IntakeBackoffTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(8, 128)]
    [InlineData(9, 256)]
    [InlineData(10, 300)]
    [InlineData(50, 300)]
    [InlineData(int.MaxValue, 300)]
    public void TheDelay_DoublesFromOneSecondToAFiveMinuteCap(int attempts, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), IntakeBackoff.Delay(attempts, 0.5));

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(20)]
    public void TheJitter_StaysWithinPlusOrMinusTwentyPercent(int attempts)
    {
        var nominal = IntakeBackoff.Delay(attempts, 0.5).TotalSeconds;

        Assert.Equal(nominal * 0.8, IntakeBackoff.Delay(attempts, 0).TotalSeconds, 6);
        Assert.Equal(nominal * 1.2, IntakeBackoff.Delay(attempts, 1).TotalSeconds, 6);
        Assert.InRange(IntakeBackoff.Delay(attempts, 0.25).TotalSeconds, nominal * 0.8, nominal * 1.2);
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(0)]
    public void ANonPositiveAttemptCount_IsTheFirstDelay(int attempts) =>
        Assert.Equal(TimeSpan.FromSeconds(1), IntakeBackoff.Delay(attempts, 0.5));
}

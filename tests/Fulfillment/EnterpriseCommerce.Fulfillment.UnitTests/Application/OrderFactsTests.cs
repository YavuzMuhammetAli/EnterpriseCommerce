using EnterpriseCommerce.Fulfillment.Application.Intakes;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Intakes;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Application;

/// <summary>Order's facts against every state of the intake (ADR-038 sections 3 and 6).</summary>
public sealed class OrderFactsTests
{
    private static readonly Guid EventId = Guid.Parse("0193c0a0-2222-7000-8000-00000000000b");

    private readonly FakeStore _store = new();
    private readonly FakeWriteGate _gate;

    public OrderFactsTests() => _gate = new FakeWriteGate(_store);

    private OrderIntake Seed(IntakeState state, Guid? tenantId = null)
    {
        var intake = OrderIntake.Await(TestData.OrderId, tenantId ?? TestData.TenantId, "EC-0000000042", EventId, "corr", TestData.T0);
        switch (state)
        {
            case IntakeState.Fulfilled:
                intake.MarkFulfilled(TestData.T0);
                break;
            case IntakeState.Closed:
                intake.Close(TestData.T0);
                break;
            case IntakeState.Rejected:
                intake.Reject("order_not_found", TestData.T0);
                break;
        }

        _store.Intakes.Add(intake);
        return intake;
    }

    private Task<string> Confirmed(Guid? tenantId = null) =>
        _gate.ExecuteAsync(
            "t",
            async (session, token) => EnterpriseCommerce.Fulfillment.Application.Common.WriteDecision.Commit(
                await OrderFacts.ApplyConfirmedAsync(session, tenantId ?? TestData.TenantId, TestData.OrderId, "EC-0000000042", EventId, "corr", token)),
            TestContext.Current.CancellationToken);

    private Task<string> Closure(string type = "OrderCancelled", Guid? tenantId = null) =>
        _gate.ExecuteAsync(
            "t",
            async (session, token) => EnterpriseCommerce.Fulfillment.Application.Common.WriteDecision.Commit(
                await OrderFacts.ApplyClosureAsync(session, tenantId ?? TestData.TenantId, TestData.OrderId, type, EventId, "corr-close", token)),
            TestContext.Current.CancellationToken);

    // --- OrderConfirmed -------------------------------------------------------------------------------------

    [Fact]
    public async Task Confirmed_WithNoIntake_InsertsAnAwaitingIntakeWithTheEventsFacts()
    {
        var effect = await Confirmed();

        Assert.Equal("intake_created", effect);
        var intake = Assert.Single(_store.Intakes);
        Assert.Equal(IntakeState.AwaitingSnapshot, intake.State);
        Assert.Equal(TestData.TenantId, intake.TenantId);
        Assert.Equal(EventId, intake.ConfirmedEventId);
        Assert.Equal("corr", intake.CorrelationId);
        Assert.Equal(_gate.Now, intake.NextAttemptAt);
    }

    [Theory]
    [InlineData(IntakeState.AwaitingSnapshot)]
    [InlineData(IntakeState.Fulfilled)]
    [InlineData(IntakeState.Rejected)]
    public async Task Confirmed_WithAnExistingIntake_ChangesNothing(IntakeState state)
    {
        var intake = Seed(state);

        var effect = await Confirmed();

        Assert.Equal("no_op", effect);
        Assert.Equal(state, intake.State);
        Assert.Single(_store.Intakes);
    }

    [Fact]
    public async Task Confirmed_AfterATombstone_IsANoOp_ThenNoFulfillmentIsEverCreated()
    {
        var closure = await Closure();
        var effect = await Confirmed();

        Assert.Equal("tombstone_written", closure);
        Assert.Equal("already_closed", effect);
        var intake = Assert.Single(_store.Intakes);
        Assert.Equal(IntakeState.Closed, intake.State);
        Assert.Empty(_store.Fulfillments);
    }

    [Fact]
    public async Task Confirmed_ForAnotherTenantsIntake_IsIgnored()
    {
        var intake = Seed(IntakeState.AwaitingSnapshot, TestData.OtherTenantId);

        var effect = await Confirmed();

        Assert.Equal(OrderFacts.OtherTenant, effect);
        Assert.Equal(IntakeState.AwaitingSnapshot, intake.State);
        Assert.Equal(TestData.OtherTenantId, intake.TenantId);
    }

    // --- OrderCancelled / OrderExpired -----------------------------------------------------------------------

    [Theory]
    [InlineData("OrderCancelled")]
    [InlineData("OrderExpired")]
    public async Task Closure_WithNoIntake_WritesATombstone(string type)
    {
        var effect = await Closure(type);

        Assert.Equal("tombstone_written", effect);
        var intake = Assert.Single(_store.Intakes);
        Assert.Equal(IntakeState.Closed, intake.State);
        Assert.Equal(TestData.TenantId, intake.TenantId);
        Assert.Equal(TestData.OrderId, intake.OrderId);
    }

    [Fact]
    public async Task Closure_OfAnAwaitingIntake_ClosesIt()
    {
        var intake = Seed(IntakeState.AwaitingSnapshot);

        var effect = await Closure();

        Assert.Equal("intake_closed", effect);
        Assert.Equal(IntakeState.Closed, intake.State);
        Assert.Empty(_store.Fulfillments);
    }

    [Theory]
    [InlineData(IntakeState.Closed)]
    public async Task Closure_OfAClosedIntake_ChangesNothing(IntakeState state)
    {
        var intake = Seed(state);

        var effect = await Closure();

        Assert.Equal("no_op", effect);
        Assert.Equal(state, intake.State);
    }

    [Fact]
    public async Task Closure_OfARejectedIntake_ClosesIt_SoItIsNeverFetchedAgain()
    {
        var intake = Seed(IntakeState.Rejected);

        var effect = await Closure();

        Assert.Equal("intake_closed", effect);
        Assert.Equal(IntakeState.Closed, intake.State);
        Assert.False(intake.Requeue(TestData.T0));
    }

    [Fact]
    public async Task Closure_ForAnotherTenant_IsIgnored_AndLeavesTheIntakeAlone()
    {
        var intake = Seed(IntakeState.AwaitingSnapshot);

        var effect = await Closure(tenantId: TestData.OtherTenantId);

        Assert.Equal(OrderFacts.OtherTenant, effect);
        Assert.Equal(IntakeState.AwaitingSnapshot, intake.State);
    }

    [Theory]
    [InlineData(FulfillmentStatus.Pending)]
    [InlineData(FulfillmentStatus.Preparing)]
    [InlineData(FulfillmentStatus.Packed)]
    public async Task Closure_OfAFulfilledOrderBeforeDispatch_CancelsTheFulfillment(FulfillmentStatus status)
    {
        Seed(IntakeState.Fulfilled);
        var fulfillment = _store.Add(TestData.At(status));

        var effect = await Closure("OrderExpired");

        Assert.Equal("cancelled", effect);
        Assert.Equal(FulfillmentStatus.Cancelled, fulfillment.Status);
        var cancelled = Assert.IsType<FulfillmentCancelled>(Assert.Single(fulfillment.DomainEvents));
        Assert.Equal("OrderExpired", cancelled.Reason);
        Assert.Equal(new EnterpriseCommerce.Fulfillment.Application.Common.MessageMetadata("corr-close", EventId.ToString()), _gate.Metadata);
        Assert.Equal(["lock-intake", "lock-fulfillment-by-order"], _gate.Calls.Where(c => c.StartsWith("lock", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(FulfillmentStatus.Shipped)]
    [InlineData(FulfillmentStatus.Delivered)]
    public async Task Closure_OfAFulfilledOrderAfterDispatch_FlagsAnInterventionAndEmitsNothing(FulfillmentStatus status)
    {
        Seed(IntakeState.Fulfilled);
        var fulfillment = _store.Add(TestData.At(status));

        var effect = await Closure();

        Assert.Equal("intervention_flagged", effect);
        Assert.Equal(status, fulfillment.Status);
        Assert.True(fulfillment.InterventionRequired);
        Assert.Empty(fulfillment.DomainEvents);
    }

    [Fact]
    public async Task Closure_RepeatedOnAFulfilledOrder_ChangesNothingTheSecondTime()
    {
        Seed(IntakeState.Fulfilled);
        var fulfillment = _store.Add(TestData.At(FulfillmentStatus.Shipped));
        await Closure();
        var version = fulfillment.Version;

        var effect = await Closure();

        Assert.Equal("no_op", effect);
        Assert.Equal(version, fulfillment.Version);
    }

    [Fact]
    public async Task Closure_OfAFulfilledOrderWhoseFulfillmentBelongsToAnotherTenant_ChangesNothing()
    {
        Seed(IntakeState.Fulfilled);
        var foreign = _store.Add(TestData.Pending(tenantId: TestData.OtherTenantId));

        var effect = await Closure();

        Assert.Equal("fulfillment_missing", effect);
        Assert.Equal(FulfillmentStatus.Pending, foreign.Status);
    }

    [Fact]
    public async Task Closure_OfAFulfilledIntakeWithoutItsFulfillment_ChangesNothing()
    {
        Seed(IntakeState.Fulfilled);

        var effect = await Closure();

        Assert.Equal("fulfillment_missing", effect);
    }
}

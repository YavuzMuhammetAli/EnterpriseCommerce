using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Domain;

/// <summary>Order's closure (ADR-037 section 6): cancelled before dispatch, an intervention flag after, a repeat changes nothing.</summary>
public sealed class FulfillmentClosureTests
{
    private static readonly DateTimeOffset Later = TestData.T0.AddHours(2);

    [Theory]
    [InlineData(FulfillmentStatus.Pending, false)]
    [InlineData(FulfillmentStatus.Preparing, false)]
    [InlineData(FulfillmentStatus.Packed, false)]
    [InlineData(FulfillmentStatus.Packed, true)]
    public void AClosureBeforeDispatch_CancelsAndEmitsFulfillmentCancelled(FulfillmentStatus status, bool withShipment)
    {
        var fulfillment = TestData.At(status, withShipment);
        var version = fulfillment.Version;

        var effect = fulfillment.ApplyClosure("OrderExpired", "corr-close", Later);

        Assert.Equal(ClosureEffect.Cancelled, effect);
        Assert.Equal(FulfillmentStatus.Cancelled, fulfillment.Status);
        Assert.Equal(version + 1, fulfillment.Version);
        Assert.False(fulfillment.InterventionRequired);
        var cancelled = Assert.IsType<FulfillmentCancelled>(Assert.Single(fulfillment.DomainEvents));
        Assert.Equal("OrderExpired", cancelled.Reason);
        Assert.Equal(version + 1, cancelled.FulfillmentVersion);
        var row = fulfillment.Transitions[^1];
        Assert.Equal(FulfillmentAction.Close, row.Action);
        Assert.Equal(status, row.FromStatus);
        Assert.Equal(FulfillmentStatus.Cancelled, row.ToStatus);
        Assert.Equal(ActorType.System, row.ActorType);
        Assert.Null(row.ActorSubject);
        Assert.Equal("corr-close", row.CorrelationId);
        Assert.Equal("OrderExpired", row.Detail);
    }

    [Theory]
    [InlineData(FulfillmentStatus.Shipped)]
    [InlineData(FulfillmentStatus.Delivered)]
    public void AClosureAfterDispatch_ChangesNoStatusAndFlagsAnIntervention(FulfillmentStatus status)
    {
        var fulfillment = TestData.At(status);
        var version = fulfillment.Version;

        var effect = fulfillment.ApplyClosure("OrderCancelled", "corr-close", Later);

        Assert.Equal(ClosureEffect.InterventionFlagged, effect);
        Assert.Equal(status, fulfillment.Status);
        Assert.True(fulfillment.InterventionRequired);
        Assert.Equal("OrderCancelled", fulfillment.InterventionReason);
        Assert.Equal(version + 1, fulfillment.Version);
        Assert.Empty(fulfillment.DomainEvents);
        var row = fulfillment.Transitions[^1];
        Assert.Equal(FulfillmentAction.FlagIntervention, row.Action);
        Assert.Equal(status, row.FromStatus);
        Assert.Equal(status, row.ToStatus);
    }

    [Theory]
    [InlineData(FulfillmentStatus.Cancelled)]
    [InlineData(FulfillmentStatus.Shipped)]
    [InlineData(FulfillmentStatus.Delivered)]
    public void ARepeatedClosure_ChangesNothing(FulfillmentStatus status)
    {
        var fulfillment = TestData.At(status);
        fulfillment.ApplyClosure("OrderCancelled", "c", Later);
        fulfillment.ClearDomainEvents();
        var version = fulfillment.Version;
        var history = fulfillment.Transitions.Count;

        var effect = fulfillment.ApplyClosure("OrderExpired", "c", Later.AddMinutes(1));

        Assert.Equal(ClosureEffect.NoOp, effect);
        Assert.Equal(version, fulfillment.Version);
        Assert.Equal(history, fulfillment.Transitions.Count);
        Assert.Empty(fulfillment.DomainEvents);
        Assert.Equal(status == FulfillmentStatus.Cancelled ? null : "OrderCancelled", fulfillment.InterventionReason);
    }

    [Fact]
    public void ACancelledFulfillment_AcceptsNoMerchantAction()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Packed, withShipment: true);
        fulfillment.ApplyClosure("OrderCancelled", "c", Later);
        fulfillment.ClearDomainEvents();

        Assert.Equal(TransitionCheck.InvalidTransition, fulfillment.Dispatch(TestData.Merchant, "c", Later));
        Assert.Equal(TransitionCheck.InvalidTransition, fulfillment.MarkPacked(TestData.Merchant, "c", Later));
        Assert.Equal(FulfillmentStatus.Cancelled, fulfillment.Status);
        Assert.Empty(fulfillment.DomainEvents);
    }

    [Fact]
    public void AClosureNeedsAReason() =>
        Assert.Throws<ArgumentException>(() => TestData.Pending().ApplyClosure(" ", "c", Later));

    [Fact]
    public void AnOverlongReason_IsBoundedInTheHistoryAndTheFlag()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Shipped);

        fulfillment.ApplyClosure(new string('r', 5000), "c", Later);

        Assert.Equal(FulfillmentTransition.MaxDetailLength, fulfillment.InterventionReason!.Length);
        Assert.Equal(FulfillmentTransition.MaxDetailLength, fulfillment.Transitions[^1].Detail!.Length);
    }
}

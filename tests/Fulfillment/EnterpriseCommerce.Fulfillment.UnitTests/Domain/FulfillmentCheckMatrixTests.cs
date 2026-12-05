using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Domain;

/// <summary>
/// Every merchant action against every status, as the verdict the write rules need (ADR-037 sections 3 and 8): a repeat
/// whose target holds, a legal change, an illegal transition, or a missing shipment.
/// </summary>
public sealed class FulfillmentCheckMatrixTests
{
    private const TransitionCheck Same = TransitionCheck.AlreadyInEffect;
    private const TransitionCheck Go = TransitionCheck.Allowed;
    private const TransitionCheck No = TransitionCheck.InvalidTransition;
    private const TransitionCheck NoShipment = TransitionCheck.ShipmentRequired;

    // Status, shipment registered?, then the verdict of: start, pack, register (a new draft), tracking (a new value), dispatch, confirm delivery.
    public static TheoryData<FulfillmentStatus, bool, TransitionCheck, TransitionCheck, TransitionCheck, TransitionCheck, TransitionCheck, TransitionCheck> Matrix() => new()
    {
        { FulfillmentStatus.Pending, false, Go, No, No, No, No, No },
        { FulfillmentStatus.Preparing, false, Same, Go, No, No, No, No },
        { FulfillmentStatus.Packed, false, No, Same, Go, NoShipment, NoShipment, No },
        { FulfillmentStatus.Packed, true, No, Same, Go, Go, Go, No },
        { FulfillmentStatus.Shipped, true, No, No, No, Go, Same, Go },
        { FulfillmentStatus.Delivered, true, No, No, No, No, No, Same },
        { FulfillmentStatus.Cancelled, false, No, No, No, No, No, No },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public void EveryMerchantAction_GetsTheDesignedVerdict(
        FulfillmentStatus status,
        bool registered,
        TransitionCheck start,
        TransitionCheck pack,
        TransitionCheck register,
        TransitionCheck tracking,
        TransitionCheck dispatch,
        TransitionCheck confirm)
    {
        var fulfillment = TestData.At(status, withShipment: registered);
        var other = TestData.Draft(carrier: "Another Carrier", tracking: "ZZ-1", note: null);

        Assert.Equal(start, fulfillment.Check(FulfillmentAction.StartPreparation));
        Assert.Equal(pack, fulfillment.Check(FulfillmentAction.MarkPacked));
        Assert.Equal(register, fulfillment.Check(FulfillmentAction.RegisterShipment, other));
        Assert.Equal(tracking, fulfillment.Check(FulfillmentAction.UpdateTracking, trackingReference: "NEW-REF-9"));
        Assert.Equal(dispatch, fulfillment.Check(FulfillmentAction.Dispatch));
        Assert.Equal(confirm, fulfillment.Check(FulfillmentAction.ConfirmDelivery));
    }

    [Fact]
    public void ARegistrationEqualToTheCurrentShipment_IsARepeat()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Packed, withShipment: true);

        Assert.Equal(Same, fulfillment.Check(FulfillmentAction.RegisterShipment, TestData.Draft()));
    }

    [Fact]
    public void ATrackingUpdateEqualToTheCurrentReference_IsARepeat()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Packed, withShipment: true);

        Assert.Equal(Same, fulfillment.Check(FulfillmentAction.UpdateTracking, trackingReference: "EX123456789"));
    }

    [Fact]
    public void ARegistrationEqualToTheShipment_IsNoRepeatOnceShipped()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Shipped);

        Assert.Equal(No, fulfillment.Check(FulfillmentAction.RegisterShipment, TestData.Draft()));
    }

    [Theory]
    [InlineData(FulfillmentAction.Create)]
    [InlineData(FulfillmentAction.Close)]
    [InlineData(FulfillmentAction.FlagIntervention)]
    public void ASystemAction_IsNoMerchantCheck(FulfillmentAction action)
    {
        var fulfillment = TestData.Pending();

        Assert.Throws<ArgumentOutOfRangeException>(() => fulfillment.Check(action));
    }

    [Fact]
    public void AnIllegalMutator_ChangesNothingAndSaysWhy()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Pending);

        var result = fulfillment.Dispatch(TestData.Merchant, TestData.Correlation, TestData.T0.AddHours(1));

        Assert.Equal(No, result);
        Assert.Equal(FulfillmentStatus.Pending, fulfillment.Status);
        Assert.Equal(1, fulfillment.Version);
        Assert.Single(fulfillment.Transitions);
        Assert.Empty(fulfillment.DomainEvents);
        Assert.Null(fulfillment.Shipment);
    }

    [Fact]
    public void ADispatchWithoutAShipment_ChangesNothingAndNeedsOne()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Packed);
        var version = fulfillment.Version;

        var result = fulfillment.Dispatch(TestData.Merchant, TestData.Correlation, TestData.T0.AddHours(1));

        Assert.Equal(NoShipment, result);
        Assert.Equal(FulfillmentStatus.Packed, fulfillment.Status);
        Assert.Equal(version, fulfillment.Version);
        Assert.Empty(fulfillment.DomainEvents);
    }

    [Fact]
    public void CheckNeverChangesTheFulfillment()
    {
        FulfillmentAggregate fulfillment = TestData.At(FulfillmentStatus.Packed, withShipment: true);
        var version = fulfillment.Version;
        var transitions = fulfillment.Transitions.Count;

        _ = fulfillment.Check(FulfillmentAction.Dispatch);
        _ = fulfillment.Check(FulfillmentAction.UpdateTracking, trackingReference: "X-1");

        Assert.Equal(version, fulfillment.Version);
        Assert.Equal(transitions, fulfillment.Transitions.Count);
    }
}

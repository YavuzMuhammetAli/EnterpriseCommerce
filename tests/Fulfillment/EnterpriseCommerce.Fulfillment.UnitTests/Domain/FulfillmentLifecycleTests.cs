using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Domain;

public sealed class FulfillmentLifecycleTests
{
    private static readonly DateTimeOffset Later = TestData.T0.AddHours(1);

    [Fact]
    public void ANewFulfillment_IsPendingAtVersionOneWithItsFirstHistoryRowAndEvent()
    {
        var fulfillment = TestData.Pending();

        Assert.Equal(FulfillmentStatus.Pending, fulfillment.Status);
        Assert.Equal(1, fulfillment.Version);
        Assert.Equal(TestData.T0, fulfillment.CreatedAt);
        Assert.Equal(TestData.Customer, fulfillment.CustomerSubject);
        var row = Assert.Single(fulfillment.Transitions);
        Assert.Equal(FulfillmentAction.Create, row.Action);
        Assert.Null(row.FromStatus);
        Assert.Equal(FulfillmentStatus.Pending, row.ToStatus);
        Assert.Equal(ActorType.System, row.ActorType);
        var created = Assert.IsType<FulfillmentCreated>(Assert.Single(fulfillment.DomainEvents));
        Assert.Equal(2, created.LineCount);
        Assert.Equal(1, created.FulfillmentVersion);
        Assert.Equal(fulfillment.OrderNumber, created.OrderNumber);
    }

    [Fact]
    public void TheFullPath_VersionsEveryChangeAndEmitsOnlyDispatchAndDelivery()
    {
        var fulfillment = TestData.Pending();
        fulfillment.ClearDomainEvents();
        var actor = TestData.Merchant;

        Assert.Equal(TransitionCheck.Allowed, fulfillment.StartPreparation(actor, "c", Later));
        Assert.Equal(TransitionCheck.Allowed, fulfillment.MarkPacked(actor, "c", Later));
        Assert.Equal(TransitionCheck.Allowed, fulfillment.RegisterShipment(TestData.Draft(tracking: null), actor, "c", Later));
        Assert.Equal(TransitionCheck.Allowed, fulfillment.UpdateTracking("EX-1", actor, "c", Later));
        Assert.Empty(fulfillment.DomainEvents);
        Assert.Equal(5, fulfillment.Version);

        Assert.Equal(TransitionCheck.Allowed, fulfillment.Dispatch(actor, "c", Later.AddMinutes(1)));
        var dispatched = Assert.IsType<ShipmentDispatched>(Assert.Single(fulfillment.DomainEvents));
        Assert.Equal(6, dispatched.FulfillmentVersion);
        Assert.Equal("Example Post", dispatched.CarrierName);
        Assert.Equal("EX-1", dispatched.TrackingReference);
        Assert.Equal(ShipmentProviderKind.Manual, dispatched.ProviderKind);
        Assert.Equal(Later.AddMinutes(1), dispatched.OccurredAt);

        Assert.Equal(TransitionCheck.Allowed, fulfillment.UpdateTracking("EX-2", actor, "c", Later.AddMinutes(2)));
        Assert.Single(fulfillment.DomainEvents);
        Assert.Equal(TransitionCheck.Allowed, fulfillment.ConfirmDelivery(actor, "c", Later.AddMinutes(3)));
        var delivered = Assert.IsType<FulfillmentDelivered>(fulfillment.DomainEvents[^1]);
        Assert.Equal(8, delivered.FulfillmentVersion);
        Assert.Equal(2, fulfillment.DomainEvents.Count);

        Assert.Equal(FulfillmentStatus.Delivered, fulfillment.Status);
        Assert.Equal(8, fulfillment.Version);
        Assert.Equal(ShipmentStatus.Delivered, fulfillment.Shipment!.Status);
        Assert.Equal(Later.AddMinutes(1), fulfillment.Shipment.DispatchedAt);
        Assert.Equal(Later.AddMinutes(3), fulfillment.Shipment.DeliveredAt);
        Assert.Equal(
            [
                FulfillmentAction.Create, FulfillmentAction.StartPreparation, FulfillmentAction.MarkPacked, FulfillmentAction.RegisterShipment,
                FulfillmentAction.UpdateTracking, FulfillmentAction.Dispatch, FulfillmentAction.UpdateTracking, FulfillmentAction.ConfirmDelivery,
            ],
            fulfillment.Transitions.Select(row => row.Action));
    }

    [Fact]
    public void EveryHistoryRow_RecordsItsActorCorrelationAndStatuses()
    {
        var fulfillment = TestData.Pending();

        fulfillment.StartPreparation(TestData.Merchant, "corr-start", Later);

        var row = fulfillment.Transitions[^1];
        Assert.Equal(ActorType.Merchant, row.ActorType);
        Assert.Equal(TestData.MerchantSubject, row.ActorSubject);
        Assert.Equal("corr-start", row.CorrelationId);
        Assert.Equal(FulfillmentStatus.Pending, row.FromStatus);
        Assert.Equal(FulfillmentStatus.Preparing, row.ToStatus);
        Assert.Equal(Later, row.OccurredAt);
        Assert.Equal(Later, fulfillment.UpdatedAt);
    }

    [Fact]
    public void AnAmendedShipment_ReplacesTheDraftAndKeepsTheRegistrationTime()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Packed, withShipment: true);
        var registeredAt = fulfillment.Shipment!.RegisteredAt;

        var result = fulfillment.RegisterShipment(TestData.Draft(carrier: "Other Post", tracking: null, note: null), TestData.Merchant, "c", Later);

        Assert.Equal(TransitionCheck.Allowed, result);
        Assert.Equal("Other Post", fulfillment.Shipment.CarrierName);
        Assert.Null(fulfillment.Shipment.TrackingReference);
        Assert.Null(fulfillment.Shipment.Note);
        Assert.Equal(registeredAt, fulfillment.Shipment.RegisteredAt);
        Assert.Equal(Later, fulfillment.Shipment.UpdatedAt);
        Assert.Equal(ShipmentStatus.Registered, fulfillment.Shipment.Status);
    }

    [Fact]
    public void ADispatchedShipment_IsNeverAmended()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Shipped);

        var result = fulfillment.RegisterShipment(TestData.Draft(carrier: "Other Post"), TestData.Merchant, "c", Later);

        Assert.Equal(TransitionCheck.InvalidTransition, result);
        Assert.Equal("Example Post", fulfillment.Shipment!.CarrierName);
    }

    [Fact]
    public void ATrackingUpdateAfterDispatch_ChangesTheShipmentAndVersionButEmitsNothing()
    {
        var fulfillment = TestData.At(FulfillmentStatus.Shipped);
        var version = fulfillment.Version;

        var result = fulfillment.UpdateTracking("NEW-REF", TestData.Merchant, "c", Later);

        Assert.Equal(TransitionCheck.Allowed, result);
        Assert.Equal("NEW-REF", fulfillment.Shipment!.TrackingReference);
        Assert.Equal(version + 1, fulfillment.Version);
        Assert.Empty(fulfillment.DomainEvents);
        Assert.Equal(FulfillmentStatus.Shipped, fulfillment.Status);
    }

    public static TheoryData<string, Func<FulfillmentAggregate>, Func<FulfillmentAggregate, TransitionCheck>> Repeats() => new()
    {
        { "start", () => TestData.At(FulfillmentStatus.Preparing), f => f.StartPreparation(TestData.Merchant, "c", Later) },
        { "pack", () => TestData.At(FulfillmentStatus.Packed), f => f.MarkPacked(TestData.Merchant, "c", Later) },
        { "register", () => TestData.At(FulfillmentStatus.Packed, withShipment: true), f => f.RegisterShipment(TestData.Draft(), TestData.Merchant, "c", Later) },
        { "tracking", () => TestData.At(FulfillmentStatus.Shipped), f => f.UpdateTracking("EX123456789", TestData.Merchant, "c", Later) },
        { "dispatch", () => TestData.At(FulfillmentStatus.Shipped), f => f.Dispatch(TestData.Merchant, "c", Later) },
        { "deliver", () => TestData.At(FulfillmentStatus.Delivered), f => f.ConfirmDelivery(TestData.Merchant, "c", Later) },
    };

    [Theory]
    [MemberData(nameof(Repeats))]
    public void ARepeat_ChangesNothing_NoVersionNoHistoryNoEvent(string name, Func<FulfillmentAggregate> build, Func<FulfillmentAggregate, TransitionCheck> repeat)
    {
        var fulfillment = build();
        var version = fulfillment.Version;
        var history = fulfillment.Transitions.Count;
        var updatedAt = fulfillment.UpdatedAt;

        var result = repeat(fulfillment);

        Assert.True(result == TransitionCheck.AlreadyInEffect, $"{name} should be a repeat.");
        Assert.Equal(version, fulfillment.Version);
        Assert.Equal(history, fulfillment.Transitions.Count);
        Assert.Equal(updatedAt, fulfillment.UpdatedAt);
        Assert.Empty(fulfillment.DomainEvents);
    }

    [Theory]
    [InlineData(FulfillmentStatus.Delivered)]
    [InlineData(FulfillmentStatus.Cancelled)]
    public void ATerminalFulfillment_NeverReopens(FulfillmentStatus terminal)
    {
        var fulfillment = TestData.At(terminal);
        var version = fulfillment.Version;
        var actor = TestData.Merchant;

        var results = new[]
        {
            fulfillment.StartPreparation(actor, "c", Later),
            fulfillment.MarkPacked(actor, "c", Later),
            fulfillment.RegisterShipment(TestData.Draft(carrier: "X"), actor, "c", Later),
            fulfillment.UpdateTracking("A-1", actor, "c", Later),
            fulfillment.Dispatch(actor, "c", Later),
        };

        Assert.All(results, result => Assert.Equal(TransitionCheck.InvalidTransition, result));
        Assert.Equal(terminal, fulfillment.Status);
        Assert.Equal(version, fulfillment.Version);
        Assert.Empty(fulfillment.DomainEvents);
    }

    [Fact]
    public void AMerchantActorNeedsASubject()
    {
        Assert.Throws<ArgumentException>(() => Actor.Merchant(" "));
        Assert.Throws<ArgumentNullException>(() => Actor.Merchant(null!));
    }

    [Fact]
    public void ACreationNeedsAnId()
    {
        Assert.Throws<ArgumentException>(() => FulfillmentAggregate.Create(Guid.Empty, TestData.Snapshot(), "c", TestData.T0));
    }
}

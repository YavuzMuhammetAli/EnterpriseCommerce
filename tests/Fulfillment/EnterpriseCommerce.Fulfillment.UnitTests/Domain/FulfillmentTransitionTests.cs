using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Domain;

public sealed class FulfillmentTransitionTests
{
    private static readonly FulfillmentAction[] AllActions = Enum.GetValues<FulfillmentAction>();

    /// <summary>The legal pairs of ADR-037 section 3, written out independently of the implementation's table.</summary>
    private static readonly (FulfillmentStatus From, FulfillmentAction Action, FulfillmentStatus To)[] Expected =
    [
        (FulfillmentStatus.Pending, FulfillmentAction.StartPreparation, FulfillmentStatus.Preparing),
        (FulfillmentStatus.Preparing, FulfillmentAction.MarkPacked, FulfillmentStatus.Packed),
        (FulfillmentStatus.Packed, FulfillmentAction.RegisterShipment, FulfillmentStatus.Packed),
        (FulfillmentStatus.Packed, FulfillmentAction.UpdateTracking, FulfillmentStatus.Packed),
        (FulfillmentStatus.Shipped, FulfillmentAction.UpdateTracking, FulfillmentStatus.Shipped),
        (FulfillmentStatus.Packed, FulfillmentAction.Dispatch, FulfillmentStatus.Shipped),
        (FulfillmentStatus.Shipped, FulfillmentAction.ConfirmDelivery, FulfillmentStatus.Delivered),
        (FulfillmentStatus.Pending, FulfillmentAction.Close, FulfillmentStatus.Cancelled),
        (FulfillmentStatus.Preparing, FulfillmentAction.Close, FulfillmentStatus.Cancelled),
        (FulfillmentStatus.Packed, FulfillmentAction.Close, FulfillmentStatus.Cancelled),
    ];

    public static TheoryData<FulfillmentStatus, FulfillmentAction> EveryPair()
    {
        var data = new TheoryData<FulfillmentStatus, FulfillmentAction>();
        foreach (var status in Enum.GetValues<FulfillmentStatus>())
        {
            foreach (var action in AllActions)
            {
                data.Add(status, action);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryPair))]
    public void EveryStatusActionPair_IsLegalExactlyWhenTheDesignSaysSo(FulfillmentStatus from, FulfillmentAction action)
    {
        var legal = Expected.SingleOrDefault(row => row.From == from && row.Action == action);

        var found = FulfillmentTransitionTable.TryGetTarget(from, action, out var target);

        Assert.Equal(legal != default, found);
        if (found)
        {
            Assert.Equal(legal.To, target);
        }
    }

    [Fact]
    public void TheTable_HoldsNoOtherPair()
    {
        Assert.Equal(Expected.Length, FulfillmentTransitionTable.All.Count());
    }

    [Theory]
    [InlineData(FulfillmentStatus.Delivered)]
    [InlineData(FulfillmentStatus.Cancelled)]
    public void ATerminalStatus_HasNoLegalAction(FulfillmentStatus terminal)
    {
        Assert.True(FulfillmentTransitionTable.IsTerminal(terminal));
        Assert.All(AllActions, action => Assert.False(FulfillmentTransitionTable.TryGetTarget(terminal, action, out _)));
    }

    [Theory]
    [InlineData(FulfillmentStatus.Pending)]
    [InlineData(FulfillmentStatus.Preparing)]
    [InlineData(FulfillmentStatus.Packed)]
    [InlineData(FulfillmentStatus.Shipped)]
    public void ANonTerminalStatus_IsNotTerminal(FulfillmentStatus status) =>
        Assert.False(FulfillmentTransitionTable.IsTerminal(status));

    [Fact]
    public void CreateIsNeverATransitionOfAnExistingFulfillment()
    {
        Assert.All(Enum.GetValues<FulfillmentStatus>(), status => Assert.False(FulfillmentTransitionTable.TryGetTarget(status, FulfillmentAction.Create, out _)));
        Assert.All(Enum.GetValues<FulfillmentStatus>(), status => Assert.False(FulfillmentTransitionTable.TryGetTarget(status, FulfillmentAction.FlagIntervention, out _)));
    }
}

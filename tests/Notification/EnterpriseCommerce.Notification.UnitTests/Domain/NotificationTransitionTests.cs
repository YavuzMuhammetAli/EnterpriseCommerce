using EnterpriseCommerce.Notification.Domain.Notifications;

namespace EnterpriseCommerce.Notification.UnitTests.Domain;

public sealed class NotificationTransitionTests
{
    private static readonly NotificationStatus[] AllStatuses = Enum.GetValues<NotificationStatus>();

    /// <summary>The table, spelled out independently of the production table: the nine allowed pairs of ADR-040 section 3.</summary>
    private static readonly HashSet<(NotificationStatus, NotificationStatus)> Expected =
    [
        (NotificationStatus.Pending, NotificationStatus.Processing),
        (NotificationStatus.RetryScheduled, NotificationStatus.Processing),
        (NotificationStatus.Processing, NotificationStatus.Processing),
        (NotificationStatus.Processing, NotificationStatus.Sent),
        (NotificationStatus.Processing, NotificationStatus.RetryScheduled),
        (NotificationStatus.Processing, NotificationStatus.Failed),
        (NotificationStatus.Processing, NotificationStatus.Suppressed),
        (NotificationStatus.Processing, NotificationStatus.RequiresIntervention),
        (NotificationStatus.RequiresIntervention, NotificationStatus.Pending),
        (NotificationStatus.RequiresIntervention, NotificationStatus.Failed),
    ];

    public static TheoryData<NotificationStatus, NotificationStatus> EveryPair()
    {
        var data = new TheoryData<NotificationStatus, NotificationStatus>();
        foreach (var from in AllStatuses)
        {
            foreach (var to in AllStatuses)
            {
                data.Add(from, to);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryPair))]
    public void EveryPairOfStates_HasTheVerdictOfTheDesign(NotificationStatus from, NotificationStatus to)
    {
        var expected = Expected.Contains((from, to)) ? TransitionVerdict.Allowed
            : from == to ? TransitionVerdict.NoOp
            : TransitionVerdict.Forbidden;

        Assert.Equal(expected, NotificationTransitions.Evaluate(from, to));
    }

    [Fact]
    public void TheTableHoldsExactlyTheTenAllowedPairs() =>
        Assert.True(Expected.SetEquals(NotificationTransitions.AllowedPairs));

    [Theory]
    [InlineData(NotificationStatus.Sent)]
    [InlineData(NotificationStatus.Failed)]
    [InlineData(NotificationStatus.Suppressed)]
    public void ATerminalState_IsFinal_NothingLeavesIt(NotificationStatus terminal)
    {
        Assert.True(terminal.IsTerminal());
        Assert.All(AllStatuses.Where(to => to != terminal), to => Assert.Equal(TransitionVerdict.Forbidden, NotificationTransitions.Evaluate(terminal, to)));
    }

    [Theory]
    [InlineData(NotificationStatus.Pending)]
    [InlineData(NotificationStatus.Processing)]
    [InlineData(NotificationStatus.RetryScheduled)]
    [InlineData(NotificationStatus.RequiresIntervention)]
    public void ANonTerminalState_IsNotTerminal(NotificationStatus status) => Assert.False(status.IsTerminal());

    [Fact]
    public void RequiresIntervention_LeavesOnlyToPendingOrFailed() =>
        Assert.Equal(
            [NotificationStatus.Pending, NotificationStatus.Failed],
            AllStatuses.Where(to => NotificationTransitions.Evaluate(NotificationStatus.RequiresIntervention, to) == TransitionVerdict.Allowed));

    [Fact]
    public void ProcessingToProcessing_IsAnAllowedTransition_NotANoOp_BecauseItIsLeaseRecovery() =>
        Assert.Equal(TransitionVerdict.Allowed, NotificationTransitions.Evaluate(NotificationStatus.Processing, NotificationStatus.Processing));
}

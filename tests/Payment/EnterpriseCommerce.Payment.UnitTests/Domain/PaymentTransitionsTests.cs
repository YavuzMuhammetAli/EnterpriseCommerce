using EnterpriseCommerce.Payment.Domain.Payments;

namespace EnterpriseCommerce.Payment.UnitTests.Domain;

/// <summary>The legal-transition table of ADR-034 section 5, checked for every pair of statuses.</summary>
public sealed class PaymentTransitionsTests
{
    /// <summary>The ADR's table, written out independently of the implementation.</summary>
    private static readonly Dictionary<PaymentStatus, PaymentStatus[]> Expected = new()
    {
        [PaymentStatus.Initiated] = [PaymentStatus.Processing, PaymentStatus.Unresolved, PaymentStatus.Succeeded, PaymentStatus.Failed, PaymentStatus.RequiresIntervention],
        [PaymentStatus.Processing] = [PaymentStatus.Succeeded, PaymentStatus.Failed, PaymentStatus.Unresolved, PaymentStatus.RequiresIntervention],
        [PaymentStatus.Unresolved] = [PaymentStatus.Processing, PaymentStatus.Succeeded, PaymentStatus.Failed, PaymentStatus.RequiresIntervention],
        [PaymentStatus.Succeeded] = [PaymentStatus.RefundPending],
        [PaymentStatus.RefundPending] = [PaymentStatus.Refunded, PaymentStatus.RequiresIntervention],
        [PaymentStatus.Failed] = [],
        [PaymentStatus.Refunded] = [],
        [PaymentStatus.RequiresIntervention] = [PaymentStatus.Processing, PaymentStatus.Unresolved, PaymentStatus.RefundPending],
    };

    public static TheoryData<PaymentStatus, PaymentStatus> EveryPair()
    {
        var data = new TheoryData<PaymentStatus, PaymentStatus>();
        foreach (var from in Enum.GetValues<PaymentStatus>())
        {
            foreach (var to in Enum.GetValues<PaymentStatus>())
            {
                data.Add(from, to);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryPair))]
    public void ATransition_IsAllowedExactlyWhenTheAdrAllowsIt(PaymentStatus from, PaymentStatus to) =>
        Assert.Equal(Expected[from].Contains(to), PaymentTransitions.IsAllowed(from, to));

    [Fact]
    public void TerminalStatuses_HaveNoWayOut()
    {
        foreach (var terminal in new[] { PaymentStatus.Failed, PaymentStatus.Refunded })
        {
            Assert.True(PaymentTransitions.IsTerminal(terminal));
            Assert.DoesNotContain(Enum.GetValues<PaymentStatus>(), to => PaymentTransitions.IsAllowed(terminal, to));
        }

        Assert.DoesNotContain(Enum.GetValues<PaymentStatus>().Except([PaymentStatus.Failed, PaymentStatus.Refunded]), PaymentTransitions.IsTerminal);
    }

    [Fact]
    public void NoStatus_TransitionsToItself_NorBackToInitiated()
    {
        foreach (var status in Enum.GetValues<PaymentStatus>())
        {
            Assert.False(PaymentTransitions.IsAllowed(status, status));
            Assert.False(PaymentTransitions.IsAllowed(status, PaymentStatus.Initiated));
        }
    }

    [Fact]
    public void ARefund_IsReachedOnlyFromASuccess_OrAnOperatorsRequeue()
    {
        var into = Enum.GetValues<PaymentStatus>().Where(from => PaymentTransitions.IsAllowed(from, PaymentStatus.RefundPending));

        Assert.Equal([PaymentStatus.Succeeded, PaymentStatus.RequiresIntervention], into);
        Assert.Equal([PaymentStatus.RefundPending], Enum.GetValues<PaymentStatus>().Where(from => PaymentTransitions.IsAllowed(from, PaymentStatus.Refunded)));
    }

    [Fact]
    public void ARequeue_ResumesOnlyTheReconcilingStatuses() =>
        Assert.Equal(
            Expected[PaymentStatus.RequiresIntervention].Order(),
            PaymentTransitions.Resumable.Order());
}

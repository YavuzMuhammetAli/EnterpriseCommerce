namespace EnterpriseCommerce.Payment.Domain.Payments;

/// <summary>
/// The legal transitions of a payment (ADR-034 section 5), and nothing else. A transition outside this table is a
/// defect: the aggregate refuses it, and the tests cover every pair.
/// </summary>
public static class PaymentTransitions
{
    private static readonly IReadOnlyDictionary<PaymentStatus, PaymentStatus[]> Allowed = new Dictionary<PaymentStatus, PaymentStatus[]>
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

    /// <summary>The statuses a payment may resume in after an operator's requeue.</summary>
    public static IReadOnlySet<PaymentStatus> Resumable { get; } = new HashSet<PaymentStatus> { PaymentStatus.Processing, PaymentStatus.Unresolved, PaymentStatus.RefundPending };

    public static bool IsAllowed(PaymentStatus from, PaymentStatus to) => Allowed[from].Contains(to);

    public static bool IsTerminal(PaymentStatus status) => status is PaymentStatus.Failed or PaymentStatus.Refunded;
}

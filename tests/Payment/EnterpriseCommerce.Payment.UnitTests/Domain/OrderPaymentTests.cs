using EnterpriseCommerce.Payment.Domain.Payments;
using static EnterpriseCommerce.Payment.UnitTests.Domain.PaymentFixtures;

namespace EnterpriseCommerce.Payment.UnitTests.Domain;

/// <summary>
/// The payment aggregate (ADR-034 section 5): every path of the charge, the reconciliation, the order's closure, the
/// refunds and the intervention, and the rules that protect money.
/// </summary>
public sealed class OrderPaymentTests
{
    [Fact]
    public void ANewPayment_IsInitiated_WithItsChargeAndFirstHistoryRecord()
    {
        var payment = New();

        Assert.Equal((PaymentStatus.Initiated, 1, OrderOutcome.Pending), (payment.Status, payment.Version, payment.OrderOutcome));
        var charge = Assert.Single(payment.Operations);
        Assert.Equal((OperationKind.Charge, 1, $"charge-{payment.Id:D}", OperationStatus.Created, 0), (charge.Kind, charge.Sequence, charge.IdempotencyKey, charge.Status, charge.SendCount));
        Assert.Equal((59.97m, "EUR"), (charge.Amount, charge.Currency));
        var record = Assert.Single(payment.History);
        Assert.Equal(((PaymentStatus?)null, PaymentStatus.Initiated, 1), (record.FromStatus, record.ToStatus, record.Version));
        Assert.Equal(Now, payment.NextAttemptAt);
        Assert.True(payment.IsLeasedBy(Lease));
        Assert.Empty(payment.DomainEvents);
    }

    public static TheoryData<CreatePayment> InvalidCommands() =>
    [
        Command(amount: 0m),
        Command(amount: -1m),
        Command(amount: 10.001m),
        Command(amount: PaymentMoney.MaxAmount + 1m),
        Command(currency: "XXX"),
        Command(method: "SIM-APPROVE"),
        Command(method: "4111 1111 1111 1111"),
        Command(window: TimeSpan.Zero),
        Command() with { OrderNumber = "42" },
        Command() with { CustomerSubject = " padded" },
        Command() with { RequestFingerprint = new byte[16] },
        Command() with { TenantId = Guid.Empty },
    ];

    [Theory]
    [MemberData(nameof(InvalidCommands))]
    public void AnInvalidPayment_IsNeverCreated(CreatePayment command) =>
        Assert.Throws<ArgumentException>(() => OrderPayment.Create(command, Now, Lease, Now.AddMinutes(1)));

    [Fact]
    public void ANeverSentCharge_IsPlannedAsASend_AndTheSendIsRecordedFirst()
    {
        var payment = New();

        Assert.Equal((PaymentAction.SendCharge, payment.Charge), payment.Plan(Now));
        Assert.True(payment.MarkSending(payment.Charge, Now));
        Assert.Equal((OperationStatus.InFlight, 1, Now), (payment.Charge.Status, payment.Charge.SendCount, payment.Charge.LastSentAt));
        Assert.Equal(PaymentStatus.Initiated, payment.Status);
    }

    [Fact]
    public void ASuccess_IsCollected_AndPublishedOnce()
    {
        var payment = Sent(Charged);

        Assert.Equal((PaymentStatus.Succeeded, 2), (payment.Status, payment.Version));
        Assert.Equal((OperationStatus.Succeeded, "sim_ch_1"), (payment.Charge.Status, payment.Charge.ProviderReference));
        Assert.Null(payment.NextAttemptAt);
        var succeeded = Assert.IsType<PaymentSucceeded>(Assert.Single(payment.DomainEvents));
        Assert.Equal((payment.Id, Merchant, payment.OrderId, 59.97m, "EUR", 2), (succeeded.PaymentId, succeeded.TenantId, succeeded.OrderId, succeeded.Amount, succeeded.Currency, succeeded.PaymentVersion));
        Assert.Equal((PaymentAction.None, (ProviderOperation?)null), payment.Plan(Now));
    }

    [Fact]
    public void ADecline_FailsThePayment_Terminally()
    {
        var payment = Sent(new ProviderAnswer.Refused("card-declined"));

        Assert.Equal((PaymentStatus.Failed, PaymentFailureReason.Declined), (payment.Status, payment.FailureReason));
        Assert.Equal((OperationStatus.Failed, "card-declined"), (payment.Charge.Status, payment.Charge.FailureCode));
        Assert.True(payment.IsTerminal);
        Assert.Equal(Now, payment.CompletedAt);
        var failed = Assert.IsType<PaymentFailed>(Assert.Single(payment.DomainEvents));
        Assert.Equal(PaymentFailureReason.Declined, failed.Reason);
    }

    [Fact]
    public void ADuplicateAnswer_NeverChangesASettledPaymentAgain()
    {
        var payment = Sent(Charged);
        payment.ClearDomainEvents();

        Assert.Equal(StepResult.Skipped, payment.ApplyChargeAnswer(payment.Charge, Charged, wasQuery: true, Now.AddSeconds(5), Policy, 0.5));
        Assert.Equal(StepResult.Skipped, payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.Refused("late"), wasQuery: false, Now.AddSeconds(5), Policy, 0.5));
        Assert.Equal((PaymentStatus.Succeeded, 2), (payment.Status, payment.Version));
        Assert.Empty(payment.DomainEvents);
        Assert.False(payment.MarkSending(payment.Charge, Now.AddSeconds(5)));
    }

    [Fact]
    public void APendingResult_IsPolledUntilItIsKnown()
    {
        var payment = Sent(new ProviderAnswer.Pending("sim_ch_1"));
        Assert.Equal((PaymentStatus.Processing, OperationStatus.Pending), (payment.Status, payment.Charge.Status));
        Assert.Equal((PaymentAction.QueryCharge, payment.Charge), payment.Plan(Now.AddSeconds(2)));

        Assert.Equal(StepResult.Waiting, payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.Pending("sim_ch_1"), wasQuery: true, Now.AddSeconds(2), Policy, 0.5));
        Assert.Equal(StepResult.Advanced, payment.ApplyChargeAnswer(payment.Charge, Charged, wasQuery: true, Now.AddSeconds(5), Policy, 0.5));

        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.Equal((1, 2), (payment.Charge.SendCount, payment.Charge.QueryCount));
    }

    [Fact]
    public void ADelayedDecline_FailsThePayment()
    {
        var payment = Sent(new ProviderAnswer.Pending("sim_ch_1"));

        payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.Refused("card-declined"), wasQuery: true, Now.AddSeconds(5), Policy, 0.5);

        Assert.Equal((PaymentStatus.Failed, PaymentFailureReason.Declined), (payment.Status, payment.FailureReason));
    }

    [Theory]
    [InlineData(true, "ProviderTimeout")]
    [InlineData(false, "ProviderUnavailable")]
    public void ATimeoutOrRefusalToProcess_IsNeverAFailure_ItIsReconciled(bool timeout, string reason)
    {
        var payment = Sent(timeout ? new ProviderAnswer.Unknown() : new ProviderAnswer.Unavailable());

        Assert.Equal(PaymentStatus.Unresolved, payment.Status);
        Assert.Equal(reason, payment.History[^1].Reason);
        Assert.Empty(payment.DomainEvents);
        Assert.Equal((PaymentAction.QueryCharge, payment.Charge), payment.Plan(Now.AddSeconds(2)));

        // The query finds the charge the timed-out send made: no second send, one charge.
        payment.ApplyChargeAnswer(payment.Charge, Charged, wasQuery: true, Now.AddSeconds(2), Policy, 0.5);
        Assert.Equal((PaymentStatus.Succeeded, 1), (payment.Status, payment.Charge.SendCount));
    }

    [Fact]
    public void ATimeoutFollowedByADecline_FailsThePayment()
    {
        var payment = Sent(new ProviderAnswer.Unknown());

        payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.Refused("card-declined"), wasQuery: true, Now.AddSeconds(2), Policy, 0.5);

        Assert.Equal((PaymentStatus.Failed, PaymentFailureReason.Declined), (payment.Status, payment.FailureReason));
    }

    [Fact]
    public void ANotFoundChargeBeforeTheDeadline_IsSentAgain_UnderTheSameKey()
    {
        var payment = Sent(new ProviderAnswer.Unavailable());
        var key = payment.Charge.IdempotencyKey;

        Assert.Equal(StepResult.Advanced, payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.NotFound(), wasQuery: true, Now.AddSeconds(2), Policy, 0.5));
        Assert.Equal(OperationStatus.Created, payment.Charge.Status);
        Assert.Equal((PaymentAction.SendCharge, payment.Charge), payment.Plan(Now.AddSeconds(2)));
        Assert.True(payment.MarkSending(payment.Charge, Now.AddSeconds(2)));
        payment.ApplyChargeAnswer(payment.Charge, Charged, wasQuery: false, Now.AddSeconds(2), Policy, 0.5);

        Assert.Equal((PaymentStatus.Succeeded, 2, key), (payment.Status, payment.Charge.SendCount, payment.Charge.IdempotencyKey));
        Assert.Single(payment.Operations);
    }

    [Fact]
    public void ANotFoundChargeAfterTheDeadline_FailsOnlyOnceTheSendHasSettled()
    {
        var payment = Sent(new ProviderAnswer.Unknown(), window: TimeSpan.FromMinutes(2));
        var afterDeadline = payment.PayBy.AddSeconds(10);
        var settled = payment.Charge.LastSentAt!.Value + Policy.SubmissionSettleTime;

        // Not settled yet: wait until the settle time, and never send again past the deadline.
        Assert.Equal((PaymentAction.QueryCharge, payment.Charge), payment.Plan(afterDeadline));
        Assert.False(payment.MarkSending(payment.Charge, afterDeadline));
        var lastSent = payment.Charge.LastSentAt!.Value;
        Assert.True(afterDeadline - lastSent >= Policy.SubmissionSettleTime);
        Assert.Equal(StepResult.Advanced, payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.NotFound(), wasQuery: true, afterDeadline, Policy, 0.5));

        Assert.Equal((PaymentStatus.Failed, PaymentFailureReason.PaymentWindowElapsed, OperationStatus.Abandoned), (payment.Status, payment.FailureReason, payment.Charge.Status));
        Assert.True(settled <= afterDeadline);
    }

    [Fact]
    public void ANotFoundCharge_BeforeItsSettleTime_WaitsForIt()
    {
        var payment = New(window: TimeSpan.FromMinutes(2));
        var sentAt = payment.PayBy.AddSeconds(-5);
        Assert.True(payment.MarkSending(payment.Charge, sentAt));
        payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.Unknown(), wasQuery: false, sentAt, Policy, 0.5);
        var justAfterDeadline = payment.PayBy.AddSeconds(5);

        Assert.Equal(StepResult.Waiting, payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.NotFound(), wasQuery: true, justAfterDeadline, Policy, 0.5));

        Assert.Equal(PaymentStatus.Unresolved, payment.Status);
        Assert.Equal(sentAt + Policy.SubmissionSettleTime, payment.NextAttemptAt);
    }

    [Fact]
    public void ANeverSentChargeAtTheDeadline_FailsWithoutASend()
    {
        var payment = New(window: TimeSpan.FromMinutes(2));
        var atDeadline = payment.PayBy;

        Assert.Equal(PaymentAction.Decide, payment.Plan(atDeadline).Action);
        Assert.False(payment.MarkSending(payment.Charge, atDeadline));
        Assert.Equal(StepResult.Advanced, payment.Decide(atDeadline, Policy));

        Assert.Equal((PaymentStatus.Failed, PaymentFailureReason.PaymentWindowElapsed, 0), (payment.Status, payment.FailureReason, payment.Charge.SendCount));
        Assert.IsType<PaymentFailed>(Assert.Single(payment.DomainEvents));
    }

    [Fact]
    public void ALostAnswer_AfterACrash_IsReconciled_NeverResentBlindly()
    {
        var payment = New();
        Assert.True(payment.MarkSending(payment.Charge, Now));

        // The process died after the send: the plan never sends again from Initiated.
        Assert.Equal(PaymentAction.Decide, payment.Plan(Now.AddMinutes(1)).Action);
        Assert.Equal(StepResult.Advanced, payment.Decide(Now.AddMinutes(1), Policy));

        Assert.Equal((PaymentStatus.Unresolved, "AnswerLost"), (payment.Status, payment.History[^1].Reason));
        Assert.Equal(PaymentAction.QueryCharge, payment.Plan(Now.AddMinutes(1)).Action);
    }

    [Fact]
    public void AClosureBeforeTheSend_StopsTheCharge()
    {
        var payment = New();

        Assert.True(payment.RecordOrderClosed(Now, Policy));

        Assert.Equal((PaymentStatus.Failed, PaymentFailureReason.OrderClosed, OrderOutcome.Closed), (payment.Status, payment.FailureReason, payment.OrderOutcome));
        Assert.Equal((OperationStatus.Abandoned, 0), (payment.Charge.Status, payment.Charge.SendCount));
        Assert.False(payment.MarkSending(payment.Charge, Now));
    }

    [Fact]
    public void AClosureAfterASuccess_StartsARefund()
    {
        var payment = Refunding();

        var refund = payment.CurrentRefund!;
        Assert.Equal((OperationKind.Refund, 1, $"refund-{payment.Id:D}-1", OperationStatus.Created), (refund.Kind, refund.Sequence, refund.IdempotencyKey, refund.Status));
        Assert.Equal((59.97m, "EUR"), (refund.Amount, refund.Currency));
        Assert.Equal((PaymentAction.SendRefund, refund), payment.Plan(Now.AddSeconds(1)));
        Assert.Equal("OrderClosed", payment.History[^1].Reason);
    }

    [Fact]
    public void ALateSuccess_AfterTheOrderClosed_IsRefundedAtOnce()
    {
        var payment = Sent(new ProviderAnswer.Unknown());
        Assert.True(payment.RecordOrderClosed(Now.AddSeconds(1), Policy));
        Assert.Equal(PaymentStatus.Unresolved, payment.Status);
        Assert.Equal(Now.AddSeconds(1), payment.NextAttemptAt);

        payment.ApplyChargeAnswer(payment.Charge, Charged, wasQuery: true, Now.AddSeconds(2), Policy, 0.5);

        Assert.Equal(PaymentStatus.RefundPending, payment.Status);
        Assert.Equal(
            [PaymentStatus.Initiated, PaymentStatus.Unresolved, PaymentStatus.Succeeded, PaymentStatus.RefundPending],
            payment.History.Select(record => record.ToStatus));
        Assert.IsType<PaymentSucceeded>(Assert.Single(payment.DomainEvents));
    }

    [Fact]
    public void AnUnresolvedChargeOfAClosedOrder_IsNeverSentAgain_AndFailsAsClosedWhenNotFound()
    {
        var payment = Sent(new ProviderAnswer.Unavailable());
        payment.RecordOrderClosed(Now.AddSeconds(1), Policy);

        var settled = Now + Policy.SubmissionSettleTime;
        payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.NotFound(), wasQuery: true, settled, Policy, 0.5);

        Assert.Equal((PaymentStatus.Failed, PaymentFailureReason.OrderClosed), (payment.Status, payment.FailureReason));
        Assert.Equal(1, payment.Charge.SendCount);
    }

    [Fact]
    public void ARefund_CompletesTheCompensation()
    {
        var payment = Refunding();
        var refund = payment.CurrentRefund!;
        Assert.True(payment.MarkSending(refund, Now.AddSeconds(2)));

        payment.ApplyRefundAnswer(refund, new ProviderAnswer.Succeeded("sim_rf_1"), wasQuery: false, Now.AddSeconds(2), Policy, 0.5);

        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.True(payment.IsTerminal);
        Assert.Equal((OperationStatus.Succeeded, "sim_rf_1"), (refund.Status, refund.ProviderReference));
        Assert.Equal(StepResult.Skipped, payment.ApplyRefundAnswer(refund, new ProviderAnswer.Succeeded("sim_rf_1"), wasQuery: true, Now.AddSeconds(3), Policy, 0.5));
    }

    [Fact]
    public void ARefundWithAnUnknownAnswer_IsReconciledByItsKey()
    {
        var payment = Refunding();
        var refund = payment.CurrentRefund!;
        payment.MarkSending(refund, Now.AddSeconds(2));
        payment.ApplyRefundAnswer(refund, new ProviderAnswer.Unknown(), wasQuery: false, Now.AddSeconds(2), Policy, 0.5);
        Assert.Equal((PaymentAction.QueryRefund, refund), payment.Plan(Now.AddSeconds(5)));

        payment.ApplyRefundAnswer(refund, new ProviderAnswer.Succeeded("sim_rf_1"), wasQuery: true, Now.AddSeconds(5), Policy, 0.5);

        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Single(payment.Operations, operation => operation.Kind == OperationKind.Refund);
    }

    [Fact]
    public void ANotFoundRefund_IsSentAgain_UnderTheSameKey()
    {
        var payment = Refunding();
        var refund = payment.CurrentRefund!;
        payment.MarkSending(refund, Now.AddSeconds(2));
        payment.ApplyRefundAnswer(refund, new ProviderAnswer.Unavailable(), wasQuery: false, Now.AddSeconds(2), Policy, 0.5);

        payment.ApplyRefundAnswer(refund, new ProviderAnswer.NotFound(), wasQuery: true, Now.AddSeconds(5), Policy, 0.5);

        Assert.Equal((PaymentAction.SendRefund, refund), payment.Plan(Now.AddSeconds(5)));
        Assert.True(payment.MarkSending(refund, Now.AddSeconds(5)));
        Assert.Equal(2, refund.SendCount);
    }

    [Fact]
    public void FailedRefunds_AreRetriedAsNewAttempts_ThenStopForAnOperator()
    {
        var payment = Refunding();
        var at = Now.AddSeconds(2);
        for (var attempt = 1; attempt <= Policy.RefundMaxAttempts; attempt++)
        {
            var refund = payment.CurrentRefund!;
            Assert.Equal(attempt, refund.Sequence);
            Assert.True(payment.MarkSending(refund, at));
            payment.ApplyRefundAnswer(refund, new ProviderAnswer.Refused("refund-rejected"), wasQuery: false, at, Policy, 0.5);
            Assert.Equal(OperationStatus.Failed, refund.Status);
            at = at.AddMinutes(1);
        }

        Assert.Equal((PaymentStatus.RequiresIntervention, InterventionReason.RefundFailed, PaymentStatus.RefundPending), (payment.Status, payment.InterventionReason, payment.ResumeStatus));
        Assert.Null(payment.NextAttemptAt);
        Assert.Equal(Policy.RefundMaxAttempts, payment.Operations.Count(operation => operation.Kind == OperationKind.Refund));

        // The charge stays recorded as a success: a failed refund never marks the payment refunded.
        Assert.Equal(OperationStatus.Succeeded, payment.Charge.Status);
        Assert.DoesNotContain(payment.History, record => record.ToStatus == PaymentStatus.Refunded);
    }

    [Fact]
    public void AnOperatorsRequeue_GivesTheRefundAFreshRound()
    {
        var payment = FailedRefunds();

        Assert.True(payment.Requeue(Now.AddHours(1)));
        Assert.Equal((PaymentStatus.RefundPending, "OperatorRequeue"), (payment.Status, payment.History[^1].Reason));
        Assert.Equal((PaymentAction.Decide, payment.CurrentRefund), payment.Plan(Now.AddHours(1)));
        Assert.Equal(StepResult.Advanced, payment.Decide(Now.AddHours(1), Policy));

        var next = payment.CurrentRefund!;
        Assert.Equal((Policy.RefundMaxAttempts + 1, OperationStatus.Created), (next.Sequence, next.Status));
        Assert.True(payment.MarkSending(next, Now.AddHours(1)));
        payment.ApplyRefundAnswer(next, new ProviderAnswer.Succeeded("sim_rf_9"), wasQuery: false, Now.AddHours(1), Policy, 0.5);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.False(payment.Requeue(Now.AddHours(2)));
    }

    [Fact]
    public void AnAcceptedChargeThatIsLaterNotFound_IsAContractViolation_NeverNotCharged()
    {
        var payment = Sent(new ProviderAnswer.Pending("sim_ch_1"));

        Assert.Equal(StepResult.Intervention, payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.NotFound(), wasQuery: true, Now.AddSeconds(3), Policy, 0.5));

        Assert.Equal((PaymentStatus.RequiresIntervention, InterventionReason.ProviderContractViolation, PaymentStatus.Processing), (payment.Status, payment.InterventionReason, payment.ResumeStatus));
        Assert.Empty(payment.DomainEvents);
    }

    [Fact]
    public void AnUnusableProviderReference_StopsForAnOperator()
    {
        var payment = Sent(new ProviderAnswer.Succeeded(new string('x', ProviderAnswer.MaxReferenceLength + 1)));

        Assert.Equal((PaymentStatus.RequiresIntervention, PaymentStatus.Unresolved), (payment.Status, payment.ResumeStatus));
    }

    [Fact]
    public void ReconciliationWithoutAnswer_IsBounded_ThenStopsForAnOperator()
    {
        var payment = Sent(new ProviderAnswer.Unknown());
        var at = Now.AddSeconds(1);
        while (payment.Status == PaymentStatus.Unresolved)
        {
            payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.Unavailable(), wasQuery: true, at, Policy, 0.5);
            at = at.AddMinutes(1);
        }

        Assert.Equal((PaymentStatus.RequiresIntervention, InterventionReason.ReconciliationTimedOut, PaymentStatus.Unresolved), (payment.Status, payment.InterventionReason, payment.ResumeStatus));
        Assert.True(at - Now >= Policy.ReconciliationTimeout);

        Assert.True(payment.Requeue(at));
        Assert.Equal((PaymentAction.QueryCharge, payment.Charge), payment.Plan(at));
    }

    [Fact]
    public void TheBackoff_GrowsWhileNoAnswerIsDefinitive()
    {
        var payment = Sent(new ProviderAnswer.Unknown());
        var delays = new List<TimeSpan>();
        var at = Now;
        for (var i = 0; i < 4; i++)
        {
            at = payment.NextAttemptAt!.Value;
            payment.ApplyChargeAnswer(payment.Charge, new ProviderAnswer.Unknown(), wasQuery: true, at, Policy, 0.5);
            delays.Add(payment.NextAttemptAt!.Value - at);
        }

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)], delays);
    }

    [Fact]
    public void TheOrdersConfirmation_IsRecordedOnlyForASuccess_AndRulesOutARefund()
    {
        var pending = New();
        Assert.False(pending.RecordOrderConfirmed(Now));

        var payment = Sent(Charged);
        Assert.True(payment.RecordOrderConfirmed(Now.AddSeconds(1)));
        Assert.Equal(OrderOutcome.Confirmed, payment.OrderOutcome);

        // A later closure of a confirmed order (impossible in Order) never refunds automatically.
        Assert.False(payment.RecordOrderClosed(Now.AddSeconds(2), Policy));
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.False(payment.RecordOrderConfirmed(Now.AddSeconds(3)));
    }

    [Fact]
    public void AConfirmedPayment_KeepsItsSuccess_ThroughAnyLaterOrderFact_AndHasNoWorkLeft()
    {
        var payment = Sent(Charged);
        Assert.True(payment.RecordOrderConfirmed(Now.AddSeconds(1)));
        var version = payment.Version;
        var history = payment.History.Count;

        // A duplicate confirmation and stale closures of either kind, in any number: none applies.
        Assert.False(payment.RecordOrderConfirmed(Now.AddSeconds(2)));
        Assert.False(payment.RecordOrderClosed(Now.AddSeconds(3), Policy));
        Assert.False(payment.RecordOrderClosed(Now.AddSeconds(4), Policy));

        Assert.Equal((PaymentStatus.Succeeded, OrderOutcome.Confirmed), (payment.Status, payment.OrderOutcome));
        Assert.Equal((version, history), (payment.Version, payment.History.Count));
        Assert.Null(payment.CurrentRefund);
        Assert.DoesNotContain(payment.Operations, operation => operation.Kind == OperationKind.Refund);
        Assert.Equal(PaymentAction.None, payment.Plan(Now.AddDays(2)).Action);
    }

    [Fact]
    public void ARepeatedClosure_ChangesNothing()
    {
        var payment = Refunding();
        var version = payment.Version;

        Assert.False(payment.RecordOrderClosed(Now.AddSeconds(5), Policy));

        Assert.Equal(version, payment.Version);
        Assert.Single(payment.Operations, operation => operation.Kind == OperationKind.Refund);
    }

    [Fact]
    public void TheHistory_IsContiguous_AndEveryRecordFollowsTheTable()
    {
        var payment = Refunding();
        var refund = payment.CurrentRefund!;
        payment.MarkSending(refund, Now.AddSeconds(2));
        payment.ApplyRefundAnswer(refund, new ProviderAnswer.Succeeded("sim_rf_1"), wasQuery: false, Now.AddSeconds(2), Policy, 0.5);

        Assert.Equal(Enumerable.Range(1, payment.Version), payment.History.Select(record => record.Version));
        foreach (var (previous, next) in payment.History.Zip(payment.History.Skip(1)))
        {
            Assert.Equal(previous.ToStatus, next.FromStatus);
            Assert.True(PaymentTransitions.IsAllowed(next.FromStatus!.Value, next.ToStatus));
        }

        Assert.Equal(payment.History.Count, payment.NewTransitions.Count);
    }

    [Fact]
    public void ALease_IsTakenOnlyWhenFreeOrExpired()
    {
        var payment = New();

        Assert.False(payment.TryLease("other", Now.AddSeconds(30), Now.AddMinutes(2)));
        Assert.True(payment.TryLease("other", Now.AddMinutes(2), Now.AddMinutes(3)));
        Assert.True(payment.IsLeasedBy("other"));
        payment.ReleaseLease();
        Assert.True(payment.TryLease(Lease, Now.AddMinutes(2), Now.AddMinutes(3)));
    }

    private static OrderPayment FailedRefunds()
    {
        var payment = Refunding();
        var at = Now.AddSeconds(2);
        while (payment.Status == PaymentStatus.RefundPending)
        {
            var refund = payment.CurrentRefund!;
            payment.MarkSending(refund, at);
            payment.ApplyRefundAnswer(refund, new ProviderAnswer.Refused("refund-rejected"), wasQuery: false, at, Policy, 0.5);
            at = at.AddMinutes(1);
        }

        return payment;
    }
}

using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;
using static EnterpriseCommerce.Order.UnitTests.Domain.OrderFixtures;

namespace EnterpriseCommerce.Order.UnitTests.Domain;

/// <summary>The saga's decision for every step outcome (ADR-031 section 6), with the order it coordinates.</summary>
public sealed class CheckoutSagaTests
{
    private static readonly StepFailure Timeout = StepFailure.Transient("timeout");

    [Fact]
    public void ANewSaga_IsDueAtOnce_LeasedToTheCheckoutRequest()
    {
        var (_, saga) = Started();

        Assert.Equal((CheckoutSagaState.ReservingStock, Now, Now, CartCompletionState.Pending), (saga.State, saga.NextAttemptAt, saga.DueAt, saga.CartCompletion));
        Assert.True(saga.IsLeasedBy(Lease));
        saga.ReleaseLease();
        Assert.False(saga.IsLeasedBy(Lease));
    }

    [Fact]
    public void AnActiveReservation_MakesTheOrderAwaitPayment_UntilItsExpiryPlusGrace()
    {
        var (order, saga) = Started();
        var answer = Answer(order);

        var result = saga.ApplyReservationOutcome(order, new ReservationOutcome.Obtained(answer), Now, Policy, 0.5);

        Assert.Equal(StepResult.Advanced, result);
        Assert.Equal(OrderStatus.AwaitingPayment, order.Status);
        Assert.Equal((CheckoutSagaState.AwaitingPayment, answer.ExpiresAt + Policy.ExpiryGrace, 0), (saga.State, saga.NextAttemptAt, saga.Attempts));
        Assert.Equal((answer.ReservationId, ReservationState.Active), (order.Reservation.ReservationId, order.Reservation.Status));
        Assert.Equal(("ReservingStock", StepResult.Advanced), (saga.NewAttempts[^1].Step, saga.NewAttempts[^1].Result));
    }

    [Theory]
    [InlineData(CheckoutFailureReason.InsufficientStock)]
    [InlineData(CheckoutFailureReason.ItemNotStocked)]
    public void ARefusal_FailsTheCheckout_WithNothingToCompensate(CheckoutFailureReason reason)
    {
        var (order, saga) = Started();

        saga.ApplyReservationOutcome(order, new ReservationOutcome.Refused(reason), Now, Policy, 0.5);

        Assert.Equal((OrderStatus.CheckoutFailed, reason), (order.Status, order.FailureReason));
        Assert.Equal((CheckoutSagaState.Completed, (DateTimeOffset?)null), (saga.State, saga.NextAttemptAt));
        Assert.Equal(ReservationState.Unknown, order.Reservation.Status);
    }

    [Fact]
    public void AReplayedExpiredReservation_FailsTheCheckout()
    {
        var (order, saga) = Started();

        saga.ApplyReservationOutcome(order, new ReservationOutcome.Obtained(Answer(order, ReservationState.Expired, version: 2)), Now, Policy, 0.5);

        Assert.Equal((OrderStatus.CheckoutFailed, CheckoutFailureReason.ReservationExpired), (order.Status, order.FailureReason));
        Assert.Equal(CheckoutSagaState.Completed, saga.State);
    }

    [Theory]
    [InlineData(ReservationState.Released)]
    [InlineData(ReservationState.Committed)]
    public void AReservationOrderNeverEnded_IsADefect(ReservationState status)
    {
        var (order, saga) = Started();

        Assert.Equal(StepResult.Stuck, saga.ApplyReservationOutcome(order, new ReservationOutcome.Obtained(Answer(order, status)), Now, Policy, 0.5));

        Assert.Equal((CheckoutSagaState.Stuck, CheckoutSagaState.ReservingStock), (saga.State, saga.StuckInState));
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Null(saga.NextAttemptAt);
    }

    [Fact]
    public void AnAnswerForOtherLines_IsADefect()
    {
        var (order, saga) = Started((19.99m, 3), (5m, 1));
        var answer = Answer(order);

        saga.ApplyReservationOutcome(order, new ReservationOutcome.Obtained(answer with { Lines = [.. answer.Lines.Take(1)] }), Now, Policy, 0.5);

        Assert.Equal((CheckoutSagaState.Stuck, "reservation-mismatch"), (saga.State, saga.LastFailureCategory));
        Assert.Null(order.Reservation.ReservationId);
    }

    [Fact]
    public void ATransientFailure_IsRetriedWithGrowingCappedBackoff()
    {
        var (order, saga) = Started();
        var now = Now;
        var delays = new List<TimeSpan>();

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.Equal(StepResult.Retrying, saga.ApplyReservationOutcome(order, new ReservationOutcome.Failed(Timeout), now, Policy, 0.5));
            delays.Add(saga.NextAttemptAt!.Value - now);
        }

        Assert.Equal([1, 2, 4, 8, 16], delays.Select(delay => delay.TotalSeconds));
        Assert.Equal((5, "timeout", OrderStatus.Pending), (saga.Attempts, saga.LastFailureCategory, order.Status));
    }

    [Fact]
    public void AfterTheReservationTimeout_TheCheckoutFails_AndTheSagaResolvesTheUnconfirmedReservation()
    {
        var (order, saga) = Started();
        var late = Now + Policy.ReservationTimeout;

        Assert.Equal(StepResult.Advanced, saga.ApplyReservationOutcome(order, new ReservationOutcome.Failed(Timeout), late, Policy, 0.5));

        Assert.Equal((OrderStatus.CheckoutFailed, CheckoutFailureReason.InventoryUnavailable), (order.Status, order.FailureReason));
        Assert.Equal((CheckoutSagaState.ResolvingUnconfirmedReservation, 0), (saga.State, saga.Attempts));
        Assert.False(order.CartClaimActive);
    }

    [Fact]
    public void ResolvingAnActiveReservation_ReleasesIt_ThenCompletes()
    {
        var (order, saga) = Unconfirmed();
        var answer = Answer(order);

        saga.ApplyResolution(order, new ReservationOutcome.Obtained(answer), new ReleaseOutcome.Ended(ReservationState.Released, 2), Now, Policy, 0.5);

        Assert.Equal(CheckoutSagaState.Completed, saga.State);
        Assert.Equal((answer.ReservationId, ReservationState.Released), (order.Reservation.ReservationId, order.Reservation.Status));
        Assert.Equal(OrderStatus.CheckoutFailed, order.Status);
    }

    [Fact]
    public void ResolvingWhenTheReleaseFails_KeepsTheLearnedReservation_ForTheCompensation()
    {
        var (order, saga) = Unconfirmed();
        var answer = Answer(order);

        saga.ApplyResolution(order, new ReservationOutcome.Obtained(answer), new ReleaseOutcome.Failed(Timeout), Now, Policy, 0.5);

        Assert.Equal((CheckoutSagaState.ReleasingReservation, 1), (saga.State, saga.Attempts));
        Assert.Equal(answer.ReservationId, order.Reservation.ReservationId);
    }

    [Fact]
    public void ResolvingARefusal_MeansNothingWasReserved()
    {
        var (order, saga) = Unconfirmed();

        saga.ApplyResolution(order, new ReservationOutcome.Refused(CheckoutFailureReason.InsufficientStock), null, Now, Policy, 0.5);

        Assert.Equal(CheckoutSagaState.Completed, saga.State);
        Assert.Equal(CheckoutFailureReason.InventoryUnavailable, order.FailureReason);
    }

    [Fact]
    public void TheAttemptBound_StopsTheSaga_ForAnOperator_AndARequeueResumesIt()
    {
        var policy = Policy with { MaxAttempts = 3 };
        var (order, saga, _) = Awaiting();
        saga.Cancel(order, Now);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            saga.ApplyReleaseOutcome(order, new ReleaseOutcome.Failed(Timeout), Now, policy, 0.5);
        }

        Assert.Equal((CheckoutSagaState.Stuck, CheckoutSagaState.ReleasingReservation, (DateTimeOffset?)null), (saga.State, saga.StuckInState, saga.NextAttemptAt));
        Assert.Equal(StepResult.Stuck, saga.NewAttempts[^1].Result);

        Assert.True(saga.Requeue(Now.AddHours(1)));
        Assert.Equal((CheckoutSagaState.ReleasingReservation, 0, Now.AddHours(1)), (saga.State, saga.Attempts, saga.NextAttemptAt));
        Assert.False(saga.Requeue(Now), "Only a stuck saga is requeued.");
    }

    [Fact]
    public void TheDeadline_ClosesThePaymentWindowAtOnce_ThenReleasesAsCompensation()
    {
        var (order, saga, reservation) = Awaiting();
        Assert.Equal(StepResult.Skipped, saga.ClosePaymentWindow(order, reservation.ExpiresAt, Policy));

        var deadline = reservation.ExpiresAt + Policy.ExpiryGrace;
        Assert.Equal(StepResult.Advanced, saga.ClosePaymentWindow(order, deadline, Policy));

        Assert.Equal((OrderStatus.Expired, OrderClosedReason.PaymentWindowElapsed), (order.Status, order.ClosedReason));
        Assert.Equal((CheckoutSagaState.ReleasingReservation, deadline), (saga.State, saga.NextAttemptAt));

        saga.ApplyReleaseOutcome(order, new ReleaseOutcome.Ended(ReservationState.Expired, 2), deadline, Policy, 0.5);
        Assert.Equal((CheckoutSagaState.Completed, ReservationState.Expired), (saga.State, order.Reservation.Status));
    }

    [Fact]
    public void ACancellation_ClosesTheOrderAtOnce_AndTheReleaseIsRetriedUntilItAnswers()
    {
        var (order, saga, _) = Awaiting();

        Assert.Equal(CancelOutcome.Cancelled, saga.Cancel(order, Now));
        Assert.Equal((OrderStatus.Cancelled, CheckoutSagaState.ReleasingReservation), (order.Status, saga.State));

        Assert.Equal(StepResult.Retrying, saga.ApplyReleaseOutcome(order, new ReleaseOutcome.Failed(Timeout), Now, Policy, 0.5));
        Assert.Equal(StepResult.Advanced, saga.ApplyReleaseOutcome(order, new ReleaseOutcome.Ended(ReservationState.Released, 2), Now, Policy, 0.5));
        Assert.Equal((CheckoutSagaState.Completed, ReservationState.Released), (saga.State, order.Reservation.Status));
        Assert.Equal(StepResult.Skipped, saga.ApplyReleaseOutcome(order, new ReleaseOutcome.Ended(ReservationState.Released, 2), Now, Policy, 0.5));
    }

    [Theory]
    [InlineData("reservation-committed", ReservationState.Committed)]
    [InlineData("reservation-active", ReservationState.Active)]
    public void AReleaseAnswerThatIsNotAnEnd_IsADefect(string category, ReservationState status)
    {
        var (order, saga, _) = Awaiting();
        saga.Cancel(order, Now);

        saga.ApplyReleaseOutcome(order, new ReleaseOutcome.Ended(status, 2), Now, Policy, 0.5);

        Assert.Equal((CheckoutSagaState.Stuck, category), (saga.State, saga.LastFailureCategory));
    }

    [Fact]
    public void AReservationExpiredEvent_ExpiresAnAwaitingOrder_AndALateDuplicateChangesNothing()
    {
        var (order, saga, reservation) = Awaiting();
        var expired = reservation with { Status = ReservationState.Expired, Version = 2 };

        Assert.True(saga.ApplyReservationExpired(order, expired, Now));
        Assert.Equal((OrderStatus.Expired, OrderClosedReason.ReservationExpired, CheckoutSagaState.Completed), (order.Status, order.ClosedReason, saga.State));

        var version = order.Version;
        Assert.False(saga.ApplyReservationExpired(order, expired, Now));
        Assert.Equal(version, order.Version);
    }

    [Fact]
    public void AReservationExpiredEvent_BeforeOrderRecordedTheReservation_FailsTheCheckout()
    {
        var (order, saga) = Started();

        Assert.True(saga.ApplyReservationExpired(order, Answer(order, ReservationState.Expired, version: 2), Now));

        Assert.Equal((OrderStatus.CheckoutFailed, CheckoutFailureReason.ReservationExpired, CheckoutSagaState.Completed), (order.Status, order.FailureReason, saga.State));
        Assert.Equal(ReservationState.Expired, order.Reservation.Status);
    }

    [Fact]
    public void AReservationExpiredEvent_CompletesAPendingRelease_OfACancelledOrder()
    {
        var (order, saga, reservation) = Awaiting();
        saga.Cancel(order, Now);

        Assert.True(saga.ApplyReservationExpired(order, reservation with { Status = ReservationState.Expired, Version = 2 }, Now));

        Assert.Equal((OrderStatus.Cancelled, CheckoutSagaState.Completed, ReservationState.Expired), (order.Status, saga.State, order.Reservation.Status));
    }

    [Fact]
    public void AReservationExpiredEvent_OfAnotherReservation_IsANoOp()
    {
        var (order, saga, _) = Awaiting();

        Assert.False(saga.ApplyReservationExpired(order, Answer(order, ReservationState.Expired), Now));

        Assert.Equal((OrderStatus.AwaitingPayment, CheckoutSagaState.AwaitingPayment), (order.Status, saga.State));
    }

    [Fact]
    public void TheCartCompletion_IsBestEffort_AndBoundedIndependentlyOfTheMainStep()
    {
        var policy = Policy with { CartCompletionMaxAttempts = 2 };
        var (_, saga) = Started();

        Assert.Equal(StepResult.Retrying, saga.ApplyCartCompletion(CartCompletionOutcome.Failed, Now, policy, 0.5));
        Assert.Equal(Now.AddSeconds(1), saga.CartCompletionDueAt);
        Assert.Equal(StepResult.Stuck, saga.ApplyCartCompletion(CartCompletionOutcome.Failed, Now, policy, 0.5));
        Assert.Equal((CartCompletionState.Abandoned, (DateTimeOffset?)null), (saga.CartCompletion, saga.CartCompletionDueAt));
        Assert.Equal(CheckoutSagaState.ReservingStock, saga.State);

        var (_, other) = Started();
        Assert.Equal(StepResult.Advanced, other.ApplyCartCompletion(CartCompletionOutcome.Answered, Now, policy, 0.5));
        Assert.Equal(StepResult.Skipped, other.ApplyCartCompletion(CartCompletionOutcome.Answered, Now, policy, 0.5));
    }

    [Fact]
    public void TheDueTime_IsTheEarlierOfTheMainStepAndThePendingCartCompletion()
    {
        var (order, saga, reservation) = Awaiting();
        Assert.Equal(Now, saga.DueAt);

        saga.ApplyCartCompletion(CartCompletionOutcome.Answered, Now, Policy, 0.5);
        Assert.Equal(reservation.ExpiresAt + Policy.ExpiryGrace, saga.DueAt);

        saga.ClosePaymentWindow(order, saga.NextAttemptAt!.Value, Policy);
        saga.ApplyReleaseOutcome(order, new ReleaseOutcome.Ended(ReservationState.Released, 2), Now, Policy, 0.5);
        Assert.Null(saga.DueAt);
    }

    [Fact]
    public void AStepForAnotherState_IsSkipped()
    {
        var (order, saga, _) = Awaiting();

        Assert.Equal(StepResult.Skipped, saga.ApplyReservationOutcome(order, new ReservationOutcome.Failed(Timeout), Now, Policy, 0.5));
        Assert.Equal(StepResult.Skipped, saga.ApplyResolution(order, new ReservationOutcome.Failed(Timeout), null, Now, Policy, 0.5));
        Assert.Equal(StepResult.Skipped, saga.ApplyReleaseOutcome(order, new ReleaseOutcome.Failed(Timeout), Now, Policy, 0.5));
        Assert.Equal(CheckoutSagaState.AwaitingPayment, saga.State);
    }

    [Fact]
    public void ASaga_CoordinatesItsOwnOrderOnly()
    {
        var (_, saga) = Started();
        var other = Place();

        Assert.Throws<ArgumentException>(() => saga.ApplyReservationOutcome(other, new ReservationOutcome.Failed(Timeout), Now, Policy, 0.5));
    }

    private static (CustomerOrder Order, CheckoutSaga Saga) Unconfirmed()
    {
        var (order, saga) = Started();
        saga.ApplyReservationOutcome(order, new ReservationOutcome.Failed(Timeout), Now + Policy.ReservationTimeout, Policy, 0.5);
        Assert.Equal(CheckoutSagaState.ResolvingUnconfirmedReservation, saga.State);
        return (order, saga);
    }
}

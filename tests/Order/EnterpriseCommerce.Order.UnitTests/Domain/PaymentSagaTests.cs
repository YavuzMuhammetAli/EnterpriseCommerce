using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;
using static EnterpriseCommerce.Order.UnitTests.Domain.OrderFixtures;

namespace EnterpriseCommerce.Order.UnitTests.Domain;

/// <summary>
/// The payment part of the checkout saga (ADR-035): the customer's request, Payment's answers and results, the commit,
/// confirmation, the deadline, cancellation during payment, and the rule that no late fact reopens an order.
/// </summary>
public sealed class PaymentSagaTests
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(2);
    private static readonly Guid PaymentId = Guid.Parse("019ad2a0-1a2b-7c3d-8e4f-5a6b7c8d9e0f");

    [Fact]
    public void APaymentRequest_IsRecorded_AndTheSagaRequestsIt_LeasedToTheRequest()
    {
        var (order, saga, reservation) = Awaiting();
        saga.ReleaseLease();
        var version = order.Version;

        Assert.Equal(PaymentRequestOutcome.Requested, saga.RequestPayment(order, "sim-approve", Margin, Now.AddMinutes(1), "request-1", Now.AddMinutes(2)));

        var payment = order.Payment!;
        Assert.Equal(("sim-approve", $"order-{order.Id:D}", reservation.ExpiresAt - Margin, OrderPaymentState.Requested), (payment.PaymentMethod, payment.IdempotencyKey, payment.PayBy, payment.State));
        Assert.Equal((OrderStatus.AwaitingPayment, version + 1), (order.Status, order.Version));
        Assert.Equal((CheckoutSagaState.RequestingPayment, Now.AddMinutes(1)), (saga.State, saga.NextAttemptAt));
        Assert.True(saga.IsLeasedBy("request-1"));
        Assert.Empty(order.DomainEvents.OfType<OrderConfirmed>());
    }

    [Fact]
    public void ARepeatedRequest_IsIdempotentByTheOrder()
    {
        var (order, saga, _) = Requested();
        var version = order.Version;

        Assert.Equal(PaymentRequestOutcome.AlreadyRequested, saga.RequestPayment(order, "sim-approve", Margin, Now.AddMinutes(1), "request-2", Now.AddMinutes(2)));
        Assert.Equal(PaymentRequestOutcome.DifferentMethod, saga.RequestPayment(order, "sim-decline", Margin, Now.AddMinutes(1), "request-2", Now.AddMinutes(2)));
        Assert.Equal(("sim-approve", version), (order.Payment!.PaymentMethod, order.Version));
    }

    [Fact]
    public void ARepeatAfterTheOrderMovedOn_StillAnswersTheOrder()
    {
        var (order, saga, _) = Requested();
        saga.ApplyPaymentCreateOutcome(order, new PaymentCreateOutcome.Accepted(PaymentId), Now.AddMinutes(1), Policy, 0.5);
        saga.ApplyPaymentSucceeded(order, PaymentId, 59.97m, "EUR", Now.AddMinutes(2));
        saga.ApplyCommitOutcome(order, new CommitOutcome.Committed(2), Now.AddMinutes(2), Policy, 0.5);
        var version = order.Version;

        Assert.Equal(PaymentRequestOutcome.AlreadyRequested, saga.RequestPayment(order, "sim-approve", Margin, Now.AddMinutes(3), "request-3", Now.AddMinutes(4)));
        Assert.Equal(PaymentRequestOutcome.DifferentMethod, saga.RequestPayment(order, "sim-decline", Margin, Now.AddMinutes(3), "request-3", Now.AddMinutes(4)));
        Assert.Equal((OrderStatus.Confirmed, version, CheckoutSagaState.Completed), (order.Status, order.Version, saga.State));
    }

    [Fact]
    public void ARequestAfterPayBy_OrForAnOrderThatDoesNotAwaitPayment_IsRefused()
    {
        var (order, saga, reservation) = Awaiting();
        Assert.Equal(PaymentRequestOutcome.WindowElapsed, saga.RequestPayment(order, "sim-approve", Margin, reservation.ExpiresAt - Margin, "r", Now.AddHours(1)));
        Assert.Null(order.Payment);

        var (pending, pendingSaga) = Started();
        Assert.Equal(PaymentRequestOutcome.NotPayable, pendingSaga.RequestPayment(pending, "sim-approve", Margin, Now, "r", Now.AddMinutes(1)));
        Assert.Throws<ArgumentException>(() => order.RequestPayment("4111 1111 1111 1111", Margin, Now));
    }

    [Fact]
    public void PaymentsAcceptance_StartsTheDeadlineTimer()
    {
        var (order, saga, reservation) = Requested();

        Assert.Equal(StepResult.Advanced, saga.ApplyPaymentCreateOutcome(order, new PaymentCreateOutcome.Accepted(PaymentId), Now.AddMinutes(1), Policy, 0.5));

        Assert.Equal((PaymentId, OrderPaymentState.Accepted), (order.Payment!.PaymentId, order.Payment.State));
        Assert.Equal((CheckoutSagaState.AwaitingPaymentResult, reservation.ExpiresAt + Policy.ExpiryGrace), (saga.State, saga.NextAttemptAt));
    }

    [Fact]
    public void ARefusedCreate_ExpiresTheOrder_AndReleasesItsStock()
    {
        var (order, saga, _) = Requested();

        saga.ApplyPaymentCreateOutcome(order, new PaymentCreateOutcome.Refused(PaymentRefusal.OrderClosed), Now.AddMinutes(1), Policy, 0.5);

        Assert.Equal((OrderStatus.Expired, OrderClosedReason.PaymentWindowElapsed, CheckoutSagaState.ReleasingReservation), (order.Status, order.ClosedReason, saga.State));
        Assert.IsType<OrderExpired>(Assert.Single(order.DomainEvents.OfType<OrderExpired>()));
    }

    [Fact]
    public void AnUnavailablePayment_IsRetried_NeverPastTheDeadline_ThenTheOrderExpires()
    {
        var (order, saga, reservation) = Requested();
        var deadline = reservation.ExpiresAt + Policy.ExpiryGrace;
        var nearDeadline = deadline.AddMilliseconds(-100);

        Assert.Equal(StepResult.Retrying, saga.ApplyPaymentCreateOutcome(order, new PaymentCreateOutcome.Failed(StepFailure.Transient("timeout")), nearDeadline, Policy, 0.5));
        Assert.True(saga.NextAttemptAt <= deadline);

        Assert.Equal(StepResult.Advanced, saga.ApplyPaymentCreateOutcome(order, new PaymentCreateOutcome.Failed(StepFailure.Transient("timeout")), deadline, Policy, 0.5));
        Assert.Equal((OrderStatus.Expired, CheckoutSagaState.ReleasingReservation), (order.Status, saga.State));
    }

    [Fact]
    public void ADefectiveCreateAnswer_StopsTheSagaForAnOperator()
    {
        var (order, saga, _) = Requested();

        saga.ApplyPaymentCreateOutcome(order, new PaymentCreateOutcome.Failed(StepFailure.Defect("idempotency-key-reused")), Now.AddMinutes(1), Policy, 0.5);

        Assert.Equal((CheckoutSagaState.Stuck, CheckoutSagaState.RequestingPayment), (saga.State, saga.StuckInState));
    }

    [Fact]
    public void AMatchingSuccess_CommitsTheStock_ThenConfirmsTheOrder()
    {
        var (order, saga, reservation) = Accepted();

        Assert.True(saga.ApplyPaymentSucceeded(order, PaymentId, 59.97m, "EUR", Now.AddMinutes(2)));
        Assert.Equal((OrderStatus.AwaitingPayment, OrderPaymentState.Succeeded, CheckoutSagaState.CommittingReservation), (order.Status, order.Payment!.State, saga.State));
        Assert.Empty(order.DomainEvents.OfType<OrderConfirmed>());

        Assert.Equal(StepResult.Advanced, saga.ApplyCommitOutcome(order, new CommitOutcome.Committed(2), Now.AddMinutes(2), Policy, 0.5));

        Assert.Equal((OrderStatus.Confirmed, ReservationState.Committed, CheckoutSagaState.Completed), (order.Status, order.Reservation.Status, saga.State));
        var confirmed = Assert.Single(order.DomainEvents.OfType<OrderConfirmed>());
        Assert.Equal((order.Id, Merchant, 59.97m, "EUR", PaymentId, order.Version), (confirmed.OrderId, confirmed.MerchantTenantId, confirmed.Total, confirmed.Currency, confirmed.PaymentId, confirmed.OrderVersion));
        Assert.Equal(reservation.ReservationId, order.Reservation.ReservationId);
    }

    public static TheoryData<Guid, decimal, string> Mismatches() => new()
    {
        { Guid.CreateVersion7(), 59.97m, "EUR" },
        { PaymentId, 59.96m, "EUR" },
        { PaymentId, 59.97m, "USD" },
    };

    [Theory]
    [MemberData(nameof(Mismatches))]
    public void AMismatchingSuccess_NeverConfirmsAnything(Guid paymentId, decimal amount, string currency)
    {
        var (order, saga, _) = Accepted();

        Assert.False(saga.ApplyPaymentSucceeded(order, paymentId, amount, currency, Now.AddMinutes(2)));

        Assert.Equal((CheckoutSagaState.AwaitingPaymentResult, OrderPaymentState.Accepted, PaymentId), (saga.State, order.Payment!.State, order.Payment.PaymentId));
    }

    [Fact]
    public void ASuccessBeforeTheCreateAnswer_RecordsThePayment_AndProceeds()
    {
        var (order, saga, _) = Requested();

        Assert.True(saga.ApplyPaymentSucceeded(order, PaymentId, 59.97m, "EUR", Now.AddMinutes(2)));

        Assert.Equal((PaymentId, CheckoutSagaState.CommittingReservation), (order.Payment!.PaymentId, saga.State));
        Assert.Equal(StepResult.Skipped, saga.ApplyPaymentCreateOutcome(order, new PaymentCreateOutcome.Accepted(PaymentId), Now.AddMinutes(2), Policy, 0.5));
    }

    [Fact]
    public void ACommitThatFindsTheReservationExpired_ExpiresTheOrder_ForPaymentToRefund()
    {
        var (order, saga, _) = Succeeded();

        saga.ApplyCommitOutcome(order, new CommitOutcome.Ended(ReservationState.Expired), Now.AddMinutes(16), Policy, 0.5);

        Assert.Equal((OrderStatus.Expired, OrderClosedReason.ReservationExpired, CheckoutSagaState.Completed), (order.Status, order.ClosedReason, saga.State));
        Assert.Single(order.DomainEvents.OfType<OrderExpired>());
        Assert.Empty(order.DomainEvents.OfType<OrderConfirmed>());
    }

    [Fact]
    public void ACommitOfAReleasedReservation_IsAContractViolation()
    {
        var (order, saga, _) = Succeeded();

        saga.ApplyCommitOutcome(order, new CommitOutcome.Ended(ReservationState.Released), Now.AddMinutes(2), Policy, 0.5);

        Assert.Equal((CheckoutSagaState.Stuck, OrderStatus.AwaitingPayment), (saga.State, order.Status));
    }

    [Fact]
    public void ATransientCommitFailure_IsRetried()
    {
        var (order, saga, _) = Succeeded();

        Assert.Equal(StepResult.Retrying, saga.ApplyCommitOutcome(order, new CommitOutcome.Failed(StepFailure.Transient("timeout")), Now.AddMinutes(2), Policy, 0.5));

        Assert.Equal((CheckoutSagaState.CommittingReservation, 1), (saga.State, saga.Attempts));
    }

    [Fact]
    public void ADecline_FailsTheCheckout_ReleasesTheCartClaim_AndTheStock()
    {
        var (order, saga, _) = Accepted();

        Assert.True(saga.ApplyPaymentFailed(order, PaymentId, declined: true, Now.AddMinutes(2)));

        Assert.Equal((OrderStatus.CheckoutFailed, CheckoutFailureReason.PaymentDeclined, false), (order.Status, order.FailureReason, order.CartClaimActive));
        Assert.Equal((CheckoutSagaState.ReleasingReservation, OrderPaymentState.Failed), (saga.State, order.Payment!.State));
        Assert.Empty(order.DomainEvents.OfType<OrderExpired>());
    }

    [Fact]
    public void AFailureForAnyOtherReason_ExpiresTheOrder()
    {
        var (order, saga, _) = Accepted();

        Assert.True(saga.ApplyPaymentFailed(order, PaymentId, declined: false, Now.AddMinutes(2)));

        Assert.Equal((OrderStatus.Expired, OrderClosedReason.PaymentWindowElapsed, CheckoutSagaState.ReleasingReservation), (order.Status, order.ClosedReason, saga.State));
    }

    [Fact]
    public void TheDeadline_ClosesTheWindowWhileTheResultIsAwaited()
    {
        var (order, saga, reservation) = Accepted();
        var deadline = reservation.ExpiresAt + Policy.ExpiryGrace;

        Assert.Equal(StepResult.Skipped, saga.ClosePaymentWindow(order, deadline.AddSeconds(-1), Policy));
        Assert.Equal(StepResult.Advanced, saga.ClosePaymentWindow(order, deadline, Policy));

        Assert.Equal((OrderStatus.Expired, CheckoutSagaState.ReleasingReservation), (order.Status, saga.State));
    }

    [Fact]
    public void TheDeadline_AlsoClosesTheWindowWhileThePaymentIsBeingRequested()
    {
        var (order, saga, reservation) = Requested();
        var deadline = reservation.ExpiresAt + Policy.ExpiryGrace;

        Assert.Equal(StepResult.Skipped, saga.ClosePaymentWindow(order, Now.AddMinutes(5), Policy));
        Assert.Equal(StepResult.Advanced, saga.ClosePaymentWindow(order, deadline, Policy));
        Assert.Equal(OrderStatus.Expired, order.Status);
    }

    [Fact]
    public void ALateSuccess_NeverReopensAClosedOrder()
    {
        var (order, saga, reservation) = Accepted();
        saga.ClosePaymentWindow(order, reservation.ExpiresAt + Policy.ExpiryGrace, Policy);
        var version = order.Version;

        Assert.False(saga.ApplyPaymentSucceeded(order, PaymentId, 59.97m, "EUR", Now.AddMinutes(20)));
        Assert.False(saga.ApplyPaymentFailed(order, PaymentId, declined: true, Now.AddMinutes(20)));

        Assert.Equal((OrderStatus.Expired, version), (order.Status, order.Version));
        Assert.False(order.Confirm(Now.AddMinutes(20)));
    }

    [Fact]
    public void TheCustomer_MayCancelWhileThePaymentIsInFlight_ButNotAfterItSucceeded()
    {
        var (requested, requestedSaga, _) = Requested();
        Assert.Equal(CancelOutcome.Cancelled, requestedSaga.Cancel(requested, Now.AddMinutes(1)));
        Assert.Equal(CheckoutSagaState.ReleasingReservation, requestedSaga.State);
        Assert.Single(requested.DomainEvents.OfType<OrderCancelled>());

        var (awaiting, awaitingSaga, _) = Accepted();
        Assert.Equal(CancelOutcome.Cancelled, awaitingSaga.Cancel(awaiting, Now.AddMinutes(1)));

        var (paid, paidSaga, _) = Succeeded();
        Assert.Equal(CancelOutcome.NotCancellable, paidSaga.Cancel(paid, Now.AddMinutes(3)));
        Assert.Equal((OrderStatus.AwaitingPayment, CheckoutSagaState.CommittingReservation), (paid.Status, paidSaga.State));
    }

    [Fact]
    public void AReservationExpiryWhileCommitting_ExpiresTheOrder()
    {
        var (order, saga, reservation) = Succeeded();

        Assert.True(saga.ApplyReservationExpired(order, reservation with { Status = ReservationState.Expired, Version = 2 }, Now.AddMinutes(16)));

        Assert.Equal((OrderStatus.Expired, OrderClosedReason.ReservationExpired, CheckoutSagaState.Completed), (order.Status, order.ClosedReason, saga.State));
    }

    [Fact]
    public void ConfirmationNeedsBothTheSuccessAndTheCommit()
    {
        var (order, _, _) = Accepted();
        Assert.False(order.Confirm(Now.AddMinutes(2)));

        var (paid, _, _) = Succeeded();
        Assert.False(paid.Confirm(Now.AddMinutes(2)), "The reservation is not committed yet.");
    }

    private static (CustomerOrder Order, CheckoutSaga Saga, ReservationRecord Reservation) Requested()
    {
        var (order, saga, reservation) = Awaiting();
        Assert.Equal(PaymentRequestOutcome.Requested, saga.RequestPayment(order, "sim-approve", Margin, Now.AddMinutes(1), Lease, Now.AddMinutes(2)));
        order.ClearDomainEvents();
        return (order, saga, reservation);
    }

    private static (CustomerOrder Order, CheckoutSaga Saga, ReservationRecord Reservation) Accepted()
    {
        var (order, saga, reservation) = Requested();
        saga.ApplyPaymentCreateOutcome(order, new PaymentCreateOutcome.Accepted(PaymentId), Now.AddMinutes(1), Policy, 0.5);
        return (order, saga, reservation);
    }

    private static (CustomerOrder Order, CheckoutSaga Saga, ReservationRecord Reservation) Succeeded()
    {
        var (order, saga, reservation) = Accepted();
        Assert.True(saga.ApplyPaymentSucceeded(order, PaymentId, 59.97m, "EUR", Now.AddMinutes(2)));
        return (order, saga, reservation);
    }
}

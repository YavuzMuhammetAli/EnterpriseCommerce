using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Order.Application.Checkout;

/// <summary>
/// Runs the due steps of one checkout saga while holding its lease (ADR-031 sections 6 and 7): the cart completion at
/// most once, then the main step of the saga's state, repeated only while a step advanced the saga and its next step
/// is due at once (a deadline, then its release). A step that failed waits for its backoff, in a later run.
/// </summary>
/// <remarks>
/// <para>
/// Every remote call happens outside a transaction, and its outcome is decided in a short transaction afterwards that
/// locks the order and its saga and first checks that the lease is still this runner's. A lost lease discards the
/// outcome: the new holder repeats the call, which is idempotent (the identical create, or a release). A crash at any
/// point therefore only repeats a safe call after the lease expires.
/// </para>
/// <para>
/// The checkout request runs it inline for a new order, and the worker for every due saga. A database failure or a
/// bug is logged and leaves the saga for the worker; the caller's cancellation stops it.
/// </para>
/// </remarks>
public sealed partial class CheckoutStepRunner(
    IOrderWriteGate gate,
    ICartCheckoutClient cart,
    IInventoryReservationClient inventory,
    IPaymentClient payment,
    CheckoutSettings settings,
    ILogger<CheckoutStepRunner> logger) : ICheckoutStepRunner
{
    /// <summary>The bound of one run: a deadline, then its release, then a spare.</summary>
    public const int MaxStepsPerRun = 4;

    public async Task RunAsync(Guid orderId, string leaseOwner, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(leaseOwner);
        try
        {
            var cartCompletionTried = false;
            for (var step = 0; step < MaxStepsPerRun; step++)
            {
                if (await PlanAsync(orderId, leaseOwner, cancellationToken) is not { } plan)
                {
                    return;
                }

                if (plan.CartCompletionDue && !cartCompletionTried)
                {
                    cartCompletionTried = true;
                    var completion = await cart.CompleteAsync(plan.CustomerSubject, plan.CartId, plan.CartVersion, plan.CorrelationId, cancellationToken);
                    if (await ApplyAsync(orderId, leaseOwner, "CartCompletion", (_, saga, now) => saga.ApplyCartCompletion(completion, now, settings.Policy(), Random.Shared.NextDouble()), cancellationToken) is null)
                    {
                        return;
                    }

                    continue;
                }

                if (!plan.MainStepDue || await RunMainStepAsync(plan, leaseOwner, cancellationToken) != StepResult.Advanced)
                {
                    break;
                }
            }

            await ReleaseLeaseAsync(orderId, leaseOwner, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The saga stays as committed; its lease expires and the worker resumes it.
            LogStepFailed(logger, exception, orderId);
        }
    }

    /// <summary>Runs the main step of the saga's state; <c>null</c> when nothing ran or the lease was lost.</summary>
    private async Task<StepResult?> RunMainStepAsync(StepPlan plan, string leaseOwner, CancellationToken cancellationToken)
    {
        var policy = settings.Policy();
        switch (plan.State)
        {
            case CheckoutSagaState.ReservingStock:
            {
                var outcome = await CreateAsync(plan, cancellationToken);
                return await ApplyAsync(plan.OrderId, leaseOwner, nameof(CheckoutSagaState.ReservingStock), (order, saga, now) =>
                    saga.ApplyReservationOutcome(order, outcome, now, policy, Random.Shared.NextDouble()), cancellationToken);
            }

            case CheckoutSagaState.ResolvingUnconfirmedReservation:
            {
                // The identical create learns whether an earlier attempt reserved stock; what it returns is released.
                var created = await CreateAsync(plan, cancellationToken);
                var released = created is ReservationOutcome.Obtained { Reservation: { Status: ReservationState.Active } reservation }
                    ? await inventory.ReleaseAsync(plan.TenantId, reservation.ReservationId, plan.CorrelationId, cancellationToken)
                    : null;
                return await ApplyAsync(plan.OrderId, leaseOwner, nameof(CheckoutSagaState.ResolvingUnconfirmedReservation), (order, saga, now) =>
                    saga.ApplyResolution(order, created, released, now, policy, Random.Shared.NextDouble()), cancellationToken);
            }

            case CheckoutSagaState.AwaitingPayment or CheckoutSagaState.AwaitingPaymentResult:
                // Local: Order's own clock closes the payment window; the release follows in the next iteration.
                return await ApplyAsync(plan.OrderId, leaseOwner, plan.State.ToString(), (order, saga, now) =>
                    saga.ClosePaymentWindow(order, now, policy), cancellationToken);

            case CheckoutSagaState.RequestingPayment:
            {
                if (plan.PastPaymentDeadline)
                {
                    return await ApplyAsync(plan.OrderId, leaseOwner, nameof(CheckoutSagaState.RequestingPayment), (order, saga, now) =>
                        saga.ClosePaymentWindow(order, now, policy), cancellationToken);
                }

                var outcome = plan.Payment is { } request
                    ? await payment.CreateAsync(request, cancellationToken)
                    : new PaymentCreateOutcome.Failed(StepFailure.Defect("payment-request-unknown"));
                return await ApplyAsync(plan.OrderId, leaseOwner, nameof(CheckoutSagaState.RequestingPayment), (order, saga, now) =>
                    saga.ApplyPaymentCreateOutcome(order, outcome, now, policy, Random.Shared.NextDouble()), cancellationToken);
            }

            case CheckoutSagaState.CommittingReservation:
            {
                var outcome = plan.ReservationId is { } reservationId
                    ? await inventory.CommitAsync(plan.TenantId, reservationId, plan.CorrelationId, cancellationToken)
                    : new CommitOutcome.Failed(StepFailure.Defect("reservation-unknown"));
                return await ApplyAsync(plan.OrderId, leaseOwner, nameof(CheckoutSagaState.CommittingReservation), (order, saga, now) =>
                    saga.ApplyCommitOutcome(order, outcome, now, policy, Random.Shared.NextDouble()), cancellationToken);
            }

            case CheckoutSagaState.ReleasingReservation:
            {
                var outcome = plan.ReservationId is { } reservationId
                    ? await inventory.ReleaseAsync(plan.TenantId, reservationId, plan.CorrelationId, cancellationToken)
                    : new ReleaseOutcome.Failed(StepFailure.Defect("reservation-unknown"));
                RecordCompensation(outcome);
                return await ApplyAsync(plan.OrderId, leaseOwner, nameof(CheckoutSagaState.ReleasingReservation), (order, saga, now) =>
                    saga.ApplyReleaseOutcome(order, outcome, now, policy, Random.Shared.NextDouble()), cancellationToken);
            }

            default:
                return null;
        }
    }

    private Task<ReservationOutcome> CreateAsync(StepPlan plan, CancellationToken cancellationToken) =>
        inventory.CreateAsync(plan.TenantId, plan.ReservationKey, plan.Lines, plan.Reference, plan.ExpiresInSeconds, plan.CorrelationId, cancellationToken);

    /// <summary>What the saga holds now, read under its locks; <c>null</c> when the lease is no longer this runner's.</summary>
    private Task<StepPlan?> PlanAsync(Guid orderId, string leaseOwner, CancellationToken cancellationToken) =>
        gate.ExecuteAsync("saga-plan", async (session, token) =>
        {
            if (await session.LockAsync(orderId, token) is not { Order: var order, Saga: var saga } || !saga.IsLeasedBy(leaseOwner))
            {
                return WriteDecision.Rollback<StepPlan?>(null);
            }

            return WriteDecision.Rollback<StepPlan?>(new StepPlan(
                order.Id,
                order.MerchantTenantId,
                order.CustomerSubject,
                order.CorrelationId,
                order.CartId,
                order.CartVersion,
                saga.State,
                saga.IsMainStepDue(session.Now),
                saga.IsCartCompletionDue(session.Now),
                order.Reservation.IdempotencyKey,
                order.Reservation.Reference,
                order.Reservation.ExpiresInSeconds,
                order.Reservation.ReservationId,
                [.. order.Lines.OrderBy(line => line.LineNumber).Select(line => new ReservationRequestLine(line.VariantId, line.Quantity))],
                order.Payment is { } request
                    ? new PaymentCreateRequest(
                        order.Id, order.MerchantTenantId, order.OrderNumber, order.CustomerSubject, order.Total, order.Currency,
                        request.PayBy, request.PaymentMethod, request.IdempotencyKey, order.CorrelationId)
                    : null,
                session.Now >= CheckoutSaga.PaymentDeadline(order, settings.Policy())));
        }, cancellationToken);

    /// <summary>
    /// Applies a step's decision in one transaction, if the lease is still this runner's; <c>null</c> when it was lost
    /// and the outcome is discarded.
    /// </summary>
    private Task<StepResult?> ApplyAsync(Guid orderId, string leaseOwner, string step, Func<CustomerOrder, CheckoutSaga, DateTimeOffset, StepResult> decide, CancellationToken cancellationToken) =>
        gate.ExecuteAsync<StepResult?>($"saga-{step}", async (session, token) =>
        {
            if (await session.LockAsync(orderId, token) is not { Order: var order, Saga: var saga } || !saga.IsLeasedBy(leaseOwner))
            {
                OrderMetrics.RecordSagaStep(step, "lease_lost");
                return WriteDecision.Rollback<StepResult?>(null);
            }

            session.UseMessageMetadata(MessageMetadata.ForRequest(order.CorrelationId)!);
            var result = decide(order, saga, session.Now);
            OrderMetrics.RecordSagaStep(step, result.ToString().ToLowerInvariant());
            if (result == StepResult.Stuck)
            {
                LogStuck(logger, orderId, step, saga.LastFailureCategory ?? "unknown");
            }

            return result == StepResult.Skipped ? WriteDecision.Rollback<StepResult?>(result) : WriteDecision.Commit<StepResult?>(result);
        }, cancellationToken);

    private Task ReleaseLeaseAsync(Guid orderId, string leaseOwner, CancellationToken cancellationToken) =>
        gate.ExecuteAsync("saga-release-lease", async (session, token) =>
        {
            if (await session.LockAsync(orderId, token) is not { Saga: var saga } || !saga.IsLeasedBy(leaseOwner))
            {
                return WriteDecision.Rollback(false);
            }

            saga.ReleaseLease();
            return WriteDecision.Commit(true);
        }, cancellationToken);

    private static void RecordCompensation(ReleaseOutcome outcome) =>
        OrderMetrics.RecordCompensation(outcome switch
        {
            ReleaseOutcome.Ended => "released",
            ReleaseOutcome.Failed { Failure.IsDefect: true } => "defect",
            _ => "retrying",
        });

    private sealed record StepPlan(
        Guid OrderId,
        Guid TenantId,
        string CustomerSubject,
        string CorrelationId,
        Guid CartId,
        int CartVersion,
        CheckoutSagaState State,
        bool MainStepDue,
        bool CartCompletionDue,
        string ReservationKey,
        string Reference,
        int ExpiresInSeconds,
        Guid? ReservationId,
        IReadOnlyList<ReservationRequestLine> Lines,
        PaymentCreateRequest? Payment,
        bool PastPaymentDeadline);

    [LoggerMessage(EventId = 5140, Level = LogLevel.Warning, Message = "A saga step of order {OrderId} failed; the worker resumes it after its lease")]
    private static partial void LogStepFailed(ILogger logger, Exception exception, Guid orderId);

    [LoggerMessage(EventId = 5141, Level = LogLevel.Error, Message = "The checkout saga of order {OrderId} is stuck in {Step} ({FailureCategory}); an operator must requeue it")]
    private static partial void LogStuck(ILogger logger, Guid orderId, string step, string failureCategory);
}

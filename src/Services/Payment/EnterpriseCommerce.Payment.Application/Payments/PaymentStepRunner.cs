using EnterpriseCommerce.Payment.Application.Common;
using EnterpriseCommerce.Payment.Application.Providers;
using EnterpriseCommerce.Payment.Domain.Payments;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Payment.Application.Payments;

/// <summary>Runs the due steps of one payment while holding its lease.</summary>
public interface IPaymentStepRunner
{
    Task RunAsync(Guid paymentId, string leaseOwner, CancellationToken cancellationToken);
}

/// <summary>
/// Runs the due steps of one payment while holding its lease (ADR-034 sections 6 and 7): sends the charge, reconciles it,
/// sends and reconciles refunds, and makes the local decisions of the deadline and the order's closure. It repeats only
/// while a step advanced the payment and its next step is due at once; a step without a definitive answer waits for its
/// backoff, in a later run.
/// </summary>
/// <remarks>
/// <para>
/// Every provider call happens outside a transaction. A send is recorded first, in its own transaction, so a crash after
/// the call is never mistaken for "never sent". The answer is applied afterwards in a short transaction that locks the
/// payment and first checks that the lease is still this runner's: a lost lease discards the answer, and the new holder
/// reconciles by key. A crash at any point therefore only repeats an idempotent provider call or query.
/// </para>
/// <para>
/// The create request runs it inline for a new payment, and the worker for every due payment. A database failure or a
/// bug is logged and leaves the payment for the worker; the caller's cancellation stops it.
/// </para>
/// </remarks>
public sealed partial class PaymentStepRunner(
    IPaymentWriteGate gate,
    IPaymentProvider provider,
    PaymentSettings settings,
    ILogger<PaymentStepRunner> logger) : IPaymentStepRunner
{
    /// <summary>The bound of one run: for example a lost answer, its query, a refund and its query.</summary>
    public const int MaxStepsPerRun = 6;

    public async Task RunAsync(Guid paymentId, string leaseOwner, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(leaseOwner);
        try
        {
            for (var step = 0; step < MaxStepsPerRun; step++)
            {
                if (await PlanAsync(paymentId, leaseOwner, cancellationToken) is not { } plan)
                {
                    return;
                }

                if (!plan.Due || plan.Action == PaymentAction.None || await RunStepAsync(plan, leaseOwner, cancellationToken) is not StepResult.Advanced)
                {
                    break;
                }
            }

            await ReleaseLeaseAsync(paymentId, leaseOwner, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The payment stays as committed; its lease expires and the worker resumes it by reconciling.
            LogStepFailed(logger, exception, paymentId);
        }
    }

    private async Task<StepResult?> RunStepAsync(StepPlan plan, string leaseOwner, CancellationToken cancellationToken)
    {
        var policy = settings.Policy();
        switch (plan.Action)
        {
            case PaymentAction.Decide:
                return await ApplyAsync(plan.PaymentId, leaseOwner, "decide", (payment, now) => payment.Decide(now, policy), cancellationToken);

            case PaymentAction.SendCharge:
            {
                if (await MarkSendingAsync(plan, leaseOwner, cancellationToken) is not true)
                {
                    // The deadline or a closure came first: plan again, which decides.
                    return StepResult.Advanced;
                }

                LogSending(logger, "charge", plan.PaymentId);
                var answer = await CallAsync("charge", () => provider.ChargeAsync(
                    new ChargeRequest(plan.OperationKey, plan.Amount, plan.Currency, plan.PaymentMethod, plan.OrderNumber), cancellationToken));
                return await ApplyAsync(plan.PaymentId, leaseOwner, "send_charge", (payment, now) =>
                    payment.ApplyChargeAnswer(OperationOf(payment, plan), answer, wasQuery: false, now, policy, Random.Shared.NextDouble()), cancellationToken);
            }

            case PaymentAction.QueryCharge:
            {
                var answer = await CallAsync("get_charge", () => provider.GetChargeAsync(plan.OperationKey, cancellationToken));
                return await ApplyAsync(plan.PaymentId, leaseOwner, "query_charge", (payment, now) =>
                    payment.ApplyChargeAnswer(OperationOf(payment, plan), answer, wasQuery: true, now, policy, Random.Shared.NextDouble()), cancellationToken);
            }

            case PaymentAction.SendRefund:
            {
                if (await MarkSendingAsync(plan, leaseOwner, cancellationToken) is not true)
                {
                    return StepResult.Advanced;
                }

                LogSending(logger, "refund", plan.PaymentId);
                var answer = await CallAsync("refund", () => provider.RefundAsync(
                    new RefundRequest(plan.OperationKey, plan.ChargeKey, plan.ChargeReference ?? string.Empty, plan.Amount, plan.Currency), cancellationToken));
                return await ApplyAsync(plan.PaymentId, leaseOwner, "send_refund", (payment, now) =>
                    payment.ApplyRefundAnswer(OperationOf(payment, plan), answer, wasQuery: false, now, policy, Random.Shared.NextDouble()), cancellationToken);
            }

            case PaymentAction.QueryRefund:
            {
                var answer = await CallAsync("get_refund", () => provider.GetRefundAsync(plan.OperationKey, cancellationToken));
                return await ApplyAsync(plan.PaymentId, leaseOwner, "query_refund", (payment, now) =>
                    payment.ApplyRefundAnswer(OperationOf(payment, plan), answer, wasQuery: true, now, policy, Random.Shared.NextDouble()), cancellationToken);
            }

            default:
                return null;
        }
    }

    /// <summary>One provider call, timed and counted. An adapter never throws for a remote failure; a bug is an unknown answer.</summary>
    private async Task<ProviderAnswer> CallAsync(string operation, Func<Task<ProviderAnswer>> call)
    {
        var started = PaymentMetrics.Start();
        ProviderAnswer answer;
        try
        {
            answer = await call();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Never interpreted as a failure: the outcome is unknown, and the payment reconciles by key.
            LogProviderThrew(logger, exception, provider.Name, operation);
            answer = new ProviderAnswer.Unknown();
        }

        PaymentMetrics.RecordProviderCall(provider.Name, operation, answer.Label, PaymentMetrics.Since(started));
        if (answer is ProviderAnswer.Unknown or ProviderAnswer.Unavailable)
        {
            LogNoDefinitiveAnswer(logger, provider.Name, operation, answer.Label);
        }

        return answer;
    }

    /// <summary>What the payment holds now, read under its lock; <c>null</c> when the lease is no longer this runner's.</summary>
    private Task<StepPlan?> PlanAsync(Guid paymentId, string leaseOwner, CancellationToken cancellationToken) =>
        gate.ExecuteAsync("payment-plan", async (session, token) =>
        {
            if (await session.LockAsync(paymentId, token) is not { } payment || !payment.IsLeasedBy(leaseOwner))
            {
                return WriteDecision.Rollback<StepPlan?>(null);
            }

            var (action, operation) = payment.Plan(session.Now);
            var charge = payment.Charge;
            return WriteDecision.Rollback<StepPlan?>(new StepPlan(
                payment.Id,
                action,
                payment.IsDue(session.Now),
                operation?.Id,
                operation?.IdempotencyKey ?? string.Empty,
                charge.IdempotencyKey,
                charge.ProviderReference,
                payment.Amount,
                payment.Currency,
                payment.PaymentMethod,
                payment.OrderNumber));
        }, cancellationToken);

    private Task<bool?> MarkSendingAsync(StepPlan plan, string leaseOwner, CancellationToken cancellationToken) =>
        gate.ExecuteAsync<bool?>("payment-mark-sending", async (session, token) =>
        {
            if (await session.LockAsync(plan.PaymentId, token) is not { } payment || !payment.IsLeasedBy(leaseOwner))
            {
                return WriteDecision.Rollback<bool?>(null);
            }

            return payment.MarkSending(OperationOf(payment, plan), session.Now)
                ? WriteDecision.Commit<bool?>(true)
                : WriteDecision.Rollback<bool?>(false);
        }, cancellationToken);

    /// <summary>
    /// Applies a step's decision in one transaction, if the lease is still this runner's; <c>null</c> when it was lost
    /// and the decision is discarded.
    /// </summary>
    private Task<StepResult?> ApplyAsync(Guid paymentId, string leaseOwner, string step, Func<OrderPayment, DateTimeOffset, StepResult> decide, CancellationToken cancellationToken) =>
        gate.ExecuteAsync<StepResult?>($"payment-{step}", async (session, token) =>
        {
            if (await session.LockAsync(paymentId, token) is not { } payment || !payment.IsLeasedBy(leaseOwner))
            {
                PaymentMetrics.RecordStep(step, "lease_lost");
                return WriteDecision.Rollback<StepResult?>(null);
            }

            session.UseMessageMetadata(MessageMetadata.ForRequest(payment.CorrelationId)!);
            var before = payment.Status;
            var result = decide(payment, session.Now);
            PaymentMetrics.RecordStep(step, result.ToString().ToLowerInvariant());
            foreach (var transition in payment.NewTransitions)
            {
                PaymentMetrics.RecordTransition(transition.ToStatus.ToString(), transition.Reason);
            }

            if (payment.Status != before)
            {
                LogTransition(logger, paymentId, before.ToString(), payment.Status.ToString(), step);
            }

            if (result == StepResult.Intervention)
            {
                LogIntervention(logger, paymentId, step, payment.InterventionReason?.ToString() ?? "unknown");
            }

            return result == StepResult.Skipped ? WriteDecision.Rollback<StepResult?>(result) : WriteDecision.Commit<StepResult?>(result);
        }, cancellationToken);

    private Task ReleaseLeaseAsync(Guid paymentId, string leaseOwner, CancellationToken cancellationToken) =>
        gate.ExecuteAsync("payment-release-lease", async (session, token) =>
        {
            if (await session.LockAsync(paymentId, token) is not { } payment || !payment.IsLeasedBy(leaseOwner))
            {
                return WriteDecision.Rollback(false);
            }

            payment.ReleaseLease();
            return WriteDecision.Commit(true);
        }, cancellationToken);

    private static ProviderOperation OperationOf(OrderPayment payment, StepPlan plan) =>
        payment.Operations.Single(operation => operation.Id == plan.OperationId);

    private sealed record StepPlan(
        Guid PaymentId,
        PaymentAction Action,
        bool Due,
        Guid? OperationId,
        string OperationKey,
        string ChargeKey,
        string? ChargeReference,
        decimal Amount,
        string Currency,
        string PaymentMethod,
        string OrderNumber);

    [LoggerMessage(EventId = 6020, Level = LogLevel.Debug, Message = "Sending the {Operation} of payment {PaymentId}")]
    private static partial void LogSending(ILogger logger, string operation, Guid paymentId);

    [LoggerMessage(EventId = 6021, Level = LogLevel.Information, Message = "Payment {PaymentId} moved from {FromStatus} to {ToStatus} ({Step})")]
    private static partial void LogTransition(ILogger logger, Guid paymentId, string fromStatus, string toStatus, string step);

    [LoggerMessage(EventId = 6022, Level = LogLevel.Warning, Message = "The {Provider} provider gave no definitive answer to {Operation} ({Answer}); the payment reconciles by key")]
    private static partial void LogNoDefinitiveAnswer(ILogger logger, string provider, string operation, string answer);

    [LoggerMessage(EventId = 6023, Level = LogLevel.Error, Message = "The {Provider} provider adapter threw on {Operation}; the outcome is taken as unknown")]
    private static partial void LogProviderThrew(ILogger logger, Exception exception, string provider, string operation);

    [LoggerMessage(EventId = 6024, Level = LogLevel.Warning, Message = "A step of payment {PaymentId} failed; the worker resumes it after its lease")]
    private static partial void LogStepFailed(ILogger logger, Exception exception, Guid paymentId);

    [LoggerMessage(EventId = 6025, Level = LogLevel.Error, Message = "Payment {PaymentId} requires intervention after {Step} ({InterventionReason}); an operator must requeue it")]
    private static partial void LogIntervention(ILogger logger, Guid paymentId, string step, string interventionReason);
}

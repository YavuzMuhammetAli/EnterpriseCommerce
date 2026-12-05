using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Intakes;
using Microsoft.Extensions.Logging;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.Application.Intakes;

/// <summary>An intake the worker claimed under a lease, as the processor needs it.</summary>
public sealed record ClaimedIntake(Guid OrderId, Guid TenantId, Guid ConfirmedEventId, string? CorrelationId, int Attempts);

/// <summary>What processing one claimed intake did.</summary>
public enum IntakeOutcome
{
    /// <summary>The fulfillment was created and the intake is fulfilled.</summary>
    Fulfilled,

    /// <summary>The intake was no longer awaiting its snapshot (closed, fulfilled or requeued by another holder): the result was discarded.</summary>
    Discarded,

    /// <summary>The answer broke the contract: the intake is rejected until an operator requeues it.</summary>
    Rejected,

    /// <summary>No usable answer: the next attempt is scheduled.</summary>
    Retry,
}

/// <summary>
/// The decision logic of one intake attempt (ADR-038 section 3). The snapshot is fetched outside any transaction; the
/// decision is then taken in one short write that re-locks the intake first, so a closure that arrived meanwhile wins.
/// The worker loop, leases and the HTTP client belong to the Infrastructure.
/// </summary>
public sealed partial class IntakeProcessor(
    IOrderSnapshotClient client,
    IFulfillmentWriteGate gate,
    ILogger<IntakeProcessor> logger,
    Func<double>? jitter = null)
{
    private readonly Func<double> _jitter = jitter ?? Random.Shared.NextDouble;

    public async Task<IntakeOutcome> ProcessAsync(ClaimedIntake intake, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intake);
        var answer = await client.GetAsync(intake.OrderId, intake.CorrelationId, cancellationToken);

        var outcome = answer.Kind switch
        {
            SnapshotAnswerKind.Found => await CreateAsync(intake, answer.Snapshot, cancellationToken),
            SnapshotAnswerKind.NotFound => await RejectAsync(intake, "order_not_found", cancellationToken),
            SnapshotAnswerKind.NotConfirmed => await RejectAsync(intake, "order_not_confirmed", cancellationToken),
            _ => await RetryAsync(intake, cancellationToken),
        };

        FulfillmentMetrics.RecordIntakeAttempt(outcome.ToString().ToLowerInvariant());
        return outcome;
    }

    private async Task<IntakeOutcome> CreateAsync(ClaimedIntake claimed, OrderSnapshotData? data, CancellationToken cancellationToken)
    {
        var snapshot = data is null
            ? null
            : OrderSnapshot.TryCreate(data.OrderId, data.TenantId, data.OrderNumber, data.CustomerSubject, data.Currency, data.ConfirmedAt, data.Lines, out _);

        // The snapshot must be the intake's own order and the tenant the event stated (ADR-014, ADR-038 section 4).
        var problem = data is null || snapshot is null ? "invalid_snapshot"
            : snapshot.OrderId != claimed.OrderId ? "order_mismatch"
            : snapshot.TenantId != claimed.TenantId ? "tenant_mismatch"
            : null;
        if (problem is not null)
        {
            return await RejectAsync(claimed, problem, cancellationToken);
        }

        return await gate.ExecuteAsync(
            "fulfillment.intake.create",
            async (session, token) =>
            {
                if (await session.LockIntakeAsync(claimed.OrderId, token) is not { State: IntakeState.AwaitingSnapshot } intake)
                {
                    return WriteDecision.Rollback(IntakeOutcome.Discarded);
                }

                var fulfillment = FulfillmentAggregate.Create(Guid.CreateVersion7(), snapshot!, claimed.CorrelationId, session.Now);
                session.UseMessageMetadata(new MessageMetadata(claimed.CorrelationId ?? claimed.ConfirmedEventId.ToString(), claimed.ConfirmedEventId.ToString()));
                session.Add(fulfillment);
                intake.MarkFulfilled(session.Now);
                FulfillmentMetrics.RecordCreated();
                return WriteDecision.Commit(IntakeOutcome.Fulfilled);
            },
            cancellationToken);
    }

    private async Task<IntakeOutcome> RejectAsync(ClaimedIntake claimed, string code, CancellationToken cancellationToken)
    {
        var outcome = await gate.ExecuteAsync(
            "fulfillment.intake.reject",
            async (session, token) =>
            {
                if (await session.LockIntakeAsync(claimed.OrderId, token) is not { State: IntakeState.AwaitingSnapshot } intake)
                {
                    return WriteDecision.Rollback(IntakeOutcome.Discarded);
                }

                intake.Reject(code, session.Now);
                return WriteDecision.Commit(IntakeOutcome.Rejected);
            },
            cancellationToken);

        if (outcome == IntakeOutcome.Rejected)
        {
            LogRejected(logger, claimed.OrderId, claimed.TenantId, code);
        }

        return outcome;
    }

    private Task<IntakeOutcome> RetryAsync(ClaimedIntake claimed, CancellationToken cancellationToken) =>
        gate.ExecuteAsync(
            "fulfillment.intake.retry",
            async (session, token) =>
            {
                if (await session.LockIntakeAsync(claimed.OrderId, token) is not { State: IntakeState.AwaitingSnapshot } intake)
                {
                    return WriteDecision.Rollback(IntakeOutcome.Discarded);
                }

                var delay = IntakeBackoff.Delay(intake.Attempts + 1, _jitter());
                intake.RecordUnavailable("snapshot_unavailable", session.Now + delay, session.Now);
                return WriteDecision.Commit(IntakeOutcome.Retry);
            },
            cancellationToken);

    [LoggerMessage(
        EventId = 8020,
        Level = LogLevel.Error,
        Message = "The intake of order {OrderId} (tenant {TenantId}) was rejected: {Code}. It needs an operator requeue.")]
    private static partial void LogRejected(ILogger logger, Guid orderId, Guid tenantId, string code);
}

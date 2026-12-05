using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.Application.Fulfillments;

/// <summary>The body of the shipment registration (FULFILLMENT_API_CONTRACT.md section 5.1): a full replacement of the draft.</summary>
public sealed record ShipmentRequest(string? CarrierName, string? TrackingReference, string? Note);

/// <summary>
/// The merchant's write use cases (ADR-037 sections 3, 4 and 8). Every write follows one order of checks: authorization,
/// the request's shape and limits, the <c>If-Match</c> header, then, under the fulfillment's row lock, the repeat rule,
/// the tag, and the transition's legality. A repeat whose target already holds answers <c>Ok</c> with the current state
/// even when its tag is stale (a lost answer to the first, successful request is its usual cause), and changes nothing.
/// </summary>
public sealed class FulfillmentCommands(IFulfillmentWriteGate gate, FulfillmentAccessAuthorizer authorizer)
{
    public Task<CommandResult<MerchantFulfillmentView>> StartPreparationAsync(
        MerchantCaller caller, Guid tenantId, Guid fulfillmentId, EntityTagPrecondition ifMatch, CancellationToken cancellationToken) =>
        ExecuteAsync(
            caller, tenantId, fulfillmentId, FulfillmentPermission.ProcessFulfillments, FulfillmentAction.StartPreparation, ifMatch, null,
            fulfillment => fulfillment.Check(FulfillmentAction.StartPreparation),
            (fulfillment, actor, now) => fulfillment.StartPreparation(actor, caller.CorrelationId, now),
            cancellationToken);

    public Task<CommandResult<MerchantFulfillmentView>> MarkPackedAsync(
        MerchantCaller caller, Guid tenantId, Guid fulfillmentId, EntityTagPrecondition ifMatch, CancellationToken cancellationToken) =>
        ExecuteAsync(
            caller, tenantId, fulfillmentId, FulfillmentPermission.ProcessFulfillments, FulfillmentAction.MarkPacked, ifMatch, null,
            fulfillment => fulfillment.Check(FulfillmentAction.MarkPacked),
            (fulfillment, actor, now) => fulfillment.MarkPacked(actor, caller.CorrelationId, now),
            cancellationToken);

    public Task<CommandResult<MerchantFulfillmentView>> RegisterShipmentAsync(
        MerchantCaller caller, Guid tenantId, Guid fulfillmentId, ShipmentRequest? request, EntityTagPrecondition ifMatch, CancellationToken cancellationToken)
    {
        var draft = ShipmentDraft.TryCreate(request?.CarrierName, request?.TrackingReference, request?.Note, out var errors);
        return ExecuteAsync(
            caller, tenantId, fulfillmentId, FulfillmentPermission.ProcessFulfillments, FulfillmentAction.RegisterShipment, ifMatch,
            draft is null ? errors : null,
            fulfillment => fulfillment.Check(FulfillmentAction.RegisterShipment, draft),
            (fulfillment, actor, now) => fulfillment.RegisterShipment(draft!, actor, caller.CorrelationId, now),
            cancellationToken);
    }

    public Task<CommandResult<MerchantFulfillmentView>> UpdateTrackingAsync(
        MerchantCaller caller, Guid tenantId, Guid fulfillmentId, string? trackingReference, EntityTagPrecondition ifMatch, CancellationToken cancellationToken)
    {
        var errors = ShipmentDraft.IsTrackingReference(trackingReference)
            ? null
            : new Dictionary<string, string[]>(StringComparer.Ordinal) { ["trackingReference"] = [ShipmentDraft.TrackingReferenceMessage] };
        return ExecuteAsync(
            caller, tenantId, fulfillmentId, FulfillmentPermission.ProcessFulfillments, FulfillmentAction.UpdateTracking, ifMatch, errors,
            fulfillment => fulfillment.Check(FulfillmentAction.UpdateTracking, trackingReference: trackingReference),
            (fulfillment, actor, now) => fulfillment.UpdateTracking(trackingReference!, actor, caller.CorrelationId, now),
            cancellationToken);
    }

    public Task<CommandResult<MerchantFulfillmentView>> DispatchAsync(
        MerchantCaller caller, Guid tenantId, Guid fulfillmentId, EntityTagPrecondition ifMatch, CancellationToken cancellationToken) =>
        ExecuteAsync(
            caller, tenantId, fulfillmentId, FulfillmentPermission.ProcessFulfillments, FulfillmentAction.Dispatch, ifMatch, null,
            fulfillment => fulfillment.Check(FulfillmentAction.Dispatch),
            (fulfillment, actor, now) => fulfillment.Dispatch(actor, caller.CorrelationId, now),
            cancellationToken);

    public Task<CommandResult<MerchantFulfillmentView>> ConfirmDeliveryAsync(
        MerchantCaller caller, Guid tenantId, Guid fulfillmentId, EntityTagPrecondition ifMatch, CancellationToken cancellationToken) =>
        ExecuteAsync(
            caller, tenantId, fulfillmentId, FulfillmentPermission.ConfirmDelivery, FulfillmentAction.ConfirmDelivery, ifMatch, null,
            fulfillment => fulfillment.Check(FulfillmentAction.ConfirmDelivery),
            (fulfillment, actor, now) => fulfillment.ConfirmDelivery(actor, caller.CorrelationId, now),
            cancellationToken);

    private async Task<CommandResult<MerchantFulfillmentView>> ExecuteAsync(
        MerchantCaller caller,
        Guid tenantId,
        Guid fulfillmentId,
        FulfillmentPermission permission,
        FulfillmentAction action,
        EntityTagPrecondition ifMatch,
        IReadOnlyDictionary<string, string[]>? shapeErrors,
        Func<FulfillmentAggregate, TransitionCheck> check,
        Func<FulfillmentAggregate, Actor, DateTimeOffset, TransitionCheck> apply,
        CancellationToken cancellationToken)
    {
        var name = action.ToString();

        // 1. Membership and permission: 404, 403 or (by exception) 503. Nothing is read or written without a verdict.
        var access = await authorizer.AuthorizeAsync(caller, tenantId, permission, cancellationToken);
        if (access != FulfillmentAccess.Allowed)
        {
            return CommandResult<MerchantFulfillmentView>.Of(FulfillmentAccessAuthorizer.StatusOf(access));
        }

        // 2. The request's shape and limits need no state.
        if (shapeErrors is not null)
        {
            return CommandResult<MerchantFulfillmentView>.Invalid(shapeErrors);
        }

        // 3. The header must be present, even for a repeat: 428 before any lock.
        if (ifMatch.Kind == EntityTagKind.Missing)
        {
            FulfillmentMetrics.RecordTransition(name, "precondition_required");
            return CommandResult<MerchantFulfillmentView>.Of(CommandStatus.PreconditionRequired);
        }

        // A malformed, weak or wildcard tag is a client bug and never a lost answer: always 412, even for a repeat.
        if (ifMatch.Kind == EntityTagKind.Malformed)
        {
            FulfillmentMetrics.RecordTransition(name, "precondition_failed");
            return CommandResult<MerchantFulfillmentView>.Of(CommandStatus.PreconditionFailed);
        }

        try
        {
            return await gate.ExecuteAsync(
                $"fulfillment.{name}",
                async (session, token) =>
                {
                    if (MessageMetadata.ForRequest(caller.CorrelationId) is { } metadata)
                    {
                        session.UseMessageMetadata(metadata);
                    }

                    // 4. The fulfillment of that tenant, locked: decided under the lock only.
                    if (await session.LockFulfillmentAsync(tenantId, fulfillmentId, token) is not { } fulfillment)
                    {
                        FulfillmentMetrics.RecordTransition(name, "not_found");
                        return WriteDecision.Rollback(CommandResult<MerchantFulfillmentView>.Of(CommandStatus.NotFound));
                    }

                    // 5. A repeat answers 200 with the current state, whatever its tag.
                    var verdict = check(fulfillment);
                    if (verdict == TransitionCheck.AlreadyInEffect)
                    {
                        FulfillmentMetrics.RecordTransition(name, "repeat");
                        return WriteDecision.Rollback(Ok(fulfillment));
                    }

                    // 6. The tag, then 7. the transition's legality.
                    if (!ifMatch.Matches(fulfillment.Version))
                    {
                        FulfillmentMetrics.RecordTransition(name, "precondition_failed");
                        return WriteDecision.Rollback(CommandResult<MerchantFulfillmentView>.Of(CommandStatus.PreconditionFailed));
                    }

                    if (verdict == TransitionCheck.ShipmentRequired)
                    {
                        FulfillmentMetrics.RecordTransition(name, "shipment_required");
                        return WriteDecision.Rollback(new CommandResult<MerchantFulfillmentView>(
                            CommandStatus.ShipmentRequired, CurrentStatus: fulfillment.Status.ToString(), Action: name));
                    }

                    if (verdict == TransitionCheck.InvalidTransition)
                    {
                        FulfillmentMetrics.RecordTransition(name, "invalid_transition");
                        return WriteDecision.Rollback(new CommandResult<MerchantFulfillmentView>(
                            CommandStatus.InvalidTransition, CurrentStatus: fulfillment.Status.ToString(), Action: name));
                    }

                    apply(fulfillment, Actor.Merchant(caller.SubjectId), session.Now);
                    FulfillmentMetrics.RecordTransition(name, "changed");
                    return WriteDecision.Commit(Ok(fulfillment));
                },
                cancellationToken);
        }
        catch (FulfillmentWriteConflictException)
        {
            FulfillmentMetrics.RecordConflict(name);
            return CommandResult<MerchantFulfillmentView>.Of(CommandStatus.ConcurrencyConflict);
        }
    }

    private static CommandResult<MerchantFulfillmentView> Ok(FulfillmentAggregate fulfillment) =>
        new(CommandStatus.Ok, FulfillmentViews.ToMerchant(fulfillment));
}

using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using FulfillmentAggregate = EnterpriseCommerce.Fulfillment.Domain.Fulfillments.Fulfillment;

namespace EnterpriseCommerce.Fulfillment.Application.Fulfillments;

/// <summary>
/// The read side (ADR-009): tracked-nothing reads of the Fulfillment database. Every read of a merchant is scoped by
/// the route's tenant, and a fulfillment of another tenant is simply not found.
/// </summary>
public interface IFulfillmentQueries
{
    /// <summary>The tenant's fulfillments, oldest first (creation time, then ID).</summary>
    Task<Page<FulfillmentSummary>> ListAsync(Guid tenantId, FulfillmentStatus? status, Guid? orderId, PageRequest page, CancellationToken cancellationToken);

    /// <summary>A tenant's fulfillment with its lines and shipment, or <c>null</c>.</summary>
    Task<FulfillmentAggregate?> FindAsync(Guid tenantId, Guid fulfillmentId, CancellationToken cancellationToken);

    /// <summary>A page of a tenant's fulfillment history, oldest first; <c>null</c> when the fulfillment does not exist in the tenant.</summary>
    Task<Page<FulfillmentTransition>?> HistoryAsync(Guid tenantId, Guid fulfillmentId, PageRequest page, CancellationToken cancellationToken);

    /// <summary>The fulfillment of an order, whatever its tenant, with lines, shipment and history; <c>null</c> when none exists. The caller decides who may see it.</summary>
    Task<FulfillmentAggregate?> FindByOrderAsync(Guid orderId, CancellationToken cancellationToken);
}

/// <summary>The authenticated storefront customer of a request: the token's subject.</summary>
public sealed record CustomerCaller(string SubjectId);

/// <summary>The reads of both audiences (FULFILLMENT_API_CONTRACT.md sections 3 and 7), with their authorization.</summary>
public sealed class FulfillmentQueryService(IFulfillmentQueries queries, FulfillmentAccessAuthorizer authorizer)
{
    public async Task<CommandResult<Page<FulfillmentSummary>>> ListAsync(
        MerchantCaller caller,
        Guid tenantId,
        string? status,
        Guid? orderId,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        var access = await authorizer.AuthorizeAsync(caller, tenantId, FulfillmentPermission.ViewFulfillments, cancellationToken);
        if (access != FulfillmentAccess.Allowed)
        {
            return CommandResult<Page<FulfillmentSummary>>.Of(FulfillmentAccessAuthorizer.StatusOf(access));
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        FulfillmentStatus? parsedStatus = null;
        if (status is not null)
        {
            if (TryParseStatus(status, out var value))
            {
                parsedStatus = value;
            }
            else
            {
                errors["status"] = [$"status must be one of: {string.Join(", ", Enum.GetNames<FulfillmentStatus>())}."];
            }
        }

        if (!PageRequest.TryCreate(page, pageSize, out var request, out var pageErrors))
        {
            foreach (var (key, messages) in pageErrors)
            {
                errors[key] = messages;
            }
        }

        if (errors.Count > 0)
        {
            return CommandResult<Page<FulfillmentSummary>>.Invalid(errors);
        }

        var result = await queries.ListAsync(tenantId, parsedStatus, orderId, request!, cancellationToken);
        return new CommandResult<Page<FulfillmentSummary>>(CommandStatus.Ok, result);
    }

    public async Task<CommandResult<MerchantFulfillmentView>> GetAsync(MerchantCaller caller, Guid tenantId, Guid fulfillmentId, CancellationToken cancellationToken)
    {
        var access = await authorizer.AuthorizeAsync(caller, tenantId, FulfillmentPermission.ViewFulfillments, cancellationToken);
        if (access != FulfillmentAccess.Allowed)
        {
            return CommandResult<MerchantFulfillmentView>.Of(FulfillmentAccessAuthorizer.StatusOf(access));
        }

        return await queries.FindAsync(tenantId, fulfillmentId, cancellationToken) is { } fulfillment
            ? new CommandResult<MerchantFulfillmentView>(CommandStatus.Ok, FulfillmentViews.ToMerchant(fulfillment))
            : CommandResult<MerchantFulfillmentView>.Of(CommandStatus.NotFound);
    }

    public async Task<CommandResult<Page<HistoryItemView>>> HistoryAsync(
        MerchantCaller caller,
        Guid tenantId,
        Guid fulfillmentId,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        var access = await authorizer.AuthorizeAsync(caller, tenantId, FulfillmentPermission.ViewFulfillments, cancellationToken);
        if (access != FulfillmentAccess.Allowed)
        {
            return CommandResult<Page<HistoryItemView>>.Of(FulfillmentAccessAuthorizer.StatusOf(access));
        }

        if (!PageRequest.TryCreate(page, pageSize, out var request, out var errors))
        {
            return CommandResult<Page<HistoryItemView>>.Invalid(errors);
        }

        if (await queries.HistoryAsync(tenantId, fulfillmentId, request, cancellationToken) is not { } history)
        {
            return CommandResult<Page<HistoryItemView>>.Of(CommandStatus.NotFound);
        }

        return new CommandResult<Page<HistoryItemView>>(
            CommandStatus.Ok,
            new Page<HistoryItemView>([.. history.Items.Select(FulfillmentViews.ToHistoryItem)], history.PageNumber, history.PageSize, history.TotalCount));
    }

    /// <summary>
    /// The customer's view of an order's fulfillment. The owner is the subject Order stated at creation, compared with
    /// the token's subject: another customer's order, an unknown order and an order without a fulfillment yet all answer
    /// <see cref="CommandStatus.NotFound"/> (ADR-037 section 7).
    /// </summary>
    public async Task<CommandResult<CustomerFulfillmentView>> GetForCustomerAsync(CustomerCaller caller, Guid orderId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await queries.FindByOrderAsync(orderId, cancellationToken) is not { } fulfillment
            || !string.Equals(fulfillment.CustomerSubject, caller.SubjectId, StringComparison.Ordinal))
        {
            return CommandResult<CustomerFulfillmentView>.Of(CommandStatus.NotFound);
        }

        return new CommandResult<CustomerFulfillmentView>(CommandStatus.Ok, FulfillmentViews.ToCustomer(fulfillment));
    }

    /// <summary>The exact status name only: no case folding and no numbers.</summary>
    private static bool TryParseStatus(string value, out FulfillmentStatus status) =>
        Enum.TryParse(value, ignoreCase: false, out status) && Enum.GetName(status) == value;
}

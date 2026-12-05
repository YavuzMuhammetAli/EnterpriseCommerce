using EnterpriseCommerce.BuildingBlocks.Authentication;
using EnterpriseCommerce.Fulfillment.Api.Common;
using EnterpriseCommerce.Fulfillment.Api.Hosting;
using EnterpriseCommerce.Fulfillment.Api.Security;
using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;

namespace EnterpriseCommerce.Fulfillment.Api.Fulfillments;

/// <summary>
/// The merchant API (FULFILLMENT_API_CONTRACT.md sections 3 to 6) under
/// <c>/api/v1/fulfillment/tenants/{tenantId}/fulfillments</c>, for merchant-portal users, and the customer's read of their
/// own order's fulfillment (section 7). Every merchant request is authorized per request by Tenant &amp; Merchant's
/// verdict (ADR-025); every read and write is scoped by the route's tenant; a customer sees only their own order.
/// There is no endpoint that creates or cancels a fulfillment.
/// </summary>
internal static class FulfillmentEndpoints
{
    public static IEndpointRouteBuilder MapFulfillmentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var merchant = endpoints.MapGroup("/api/v1/fulfillment/tenants/{tenantId:guid}/fulfillments")
            .RequireAuthorization(FulfillmentSecuritySetup.MerchantUserPolicy)
            .WithRequestSizeLimit()
            .AddEndpointFilter(NoStore);
        merchant.MapGet("/", ListAsync);
        merchant.MapGet("/{fulfillmentId:guid}", GetAsync);
        merchant.MapGet("/{fulfillmentId:guid}/history", HistoryAsync);
        merchant.MapPost("/{fulfillmentId:guid}/preparation", (HttpContext http, Guid tenantId, Guid fulfillmentId, FulfillmentCommands commands, CancellationToken ct) =>
            WriteAsync(http, c => commands.StartPreparationAsync(c, tenantId, fulfillmentId, EntityTags.ReadIfMatch(http.Request), ct)));
        merchant.MapPost("/{fulfillmentId:guid}/packing", (HttpContext http, Guid tenantId, Guid fulfillmentId, FulfillmentCommands commands, CancellationToken ct) =>
            WriteAsync(http, c => commands.MarkPackedAsync(c, tenantId, fulfillmentId, EntityTags.ReadIfMatch(http.Request), ct)));
        merchant.MapPut("/{fulfillmentId:guid}/shipment", (HttpContext http, Guid tenantId, Guid fulfillmentId, ShipmentBody body, FulfillmentCommands commands, CancellationToken ct) =>
            WriteAsync(http, c => commands.RegisterShipmentAsync(c, tenantId, fulfillmentId, new ShipmentRequest(body.CarrierName, body.TrackingReference, body.Note), EntityTags.ReadIfMatch(http.Request), ct)));
        merchant.MapPut("/{fulfillmentId:guid}/shipment/tracking", (HttpContext http, Guid tenantId, Guid fulfillmentId, TrackingBody body, FulfillmentCommands commands, CancellationToken ct) =>
            WriteAsync(http, c => commands.UpdateTrackingAsync(c, tenantId, fulfillmentId, body.TrackingReference, EntityTags.ReadIfMatch(http.Request), ct)));
        merchant.MapPost("/{fulfillmentId:guid}/dispatch", (HttpContext http, Guid tenantId, Guid fulfillmentId, FulfillmentCommands commands, CancellationToken ct) =>
            WriteAsync(http, c => commands.DispatchAsync(c, tenantId, fulfillmentId, EntityTags.ReadIfMatch(http.Request), ct)));
        merchant.MapPost("/{fulfillmentId:guid}/delivery", (HttpContext http, Guid tenantId, Guid fulfillmentId, FulfillmentCommands commands, CancellationToken ct) =>
            WriteAsync(http, c => commands.ConfirmDeliveryAsync(c, tenantId, fulfillmentId, EntityTags.ReadIfMatch(http.Request), ct)));

        endpoints.MapGet("/api/v1/fulfillment/orders/{orderId:guid}", GetForCustomerAsync)
            .RequireAuthorization(FulfillmentSecuritySetup.CustomerPolicy)
            .AddEndpointFilter(NoStore);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(
        HttpContext httpContext,
        Guid tenantId,
        [FromQuery] string? status,
        [FromQuery] Guid? orderId,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        FulfillmentQueryService service,
        CancellationToken cancellationToken)
    {
        if (MerchantCallerOf(httpContext) is not { } caller)
        {
            return Results.Forbid(authenticationSchemes: [FulfillmentSecuritySetup.MerchantScheme]);
        }

        var result = await service.ListAsync(caller, tenantId, status, orderId, page, pageSize, cancellationToken);
        return result.Status == CommandStatus.Ok ? Results.Ok(PageResponse<FulfillmentSummary>.Of(result.Value!)) : Problems.For(result);
    }

    private static async Task<IResult> GetAsync(HttpContext httpContext, Guid tenantId, Guid fulfillmentId, FulfillmentQueryService service, CancellationToken cancellationToken)
    {
        if (MerchantCallerOf(httpContext) is not { } caller)
        {
            return Results.Forbid(authenticationSchemes: [FulfillmentSecuritySetup.MerchantScheme]);
        }

        var result = await service.GetAsync(caller, tenantId, fulfillmentId, cancellationToken);
        return Respond(httpContext, result);
    }

    private static async Task<IResult> HistoryAsync(
        HttpContext httpContext,
        Guid tenantId,
        Guid fulfillmentId,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        FulfillmentQueryService service,
        CancellationToken cancellationToken)
    {
        if (MerchantCallerOf(httpContext) is not { } caller)
        {
            return Results.Forbid(authenticationSchemes: [FulfillmentSecuritySetup.MerchantScheme]);
        }

        var result = await service.HistoryAsync(caller, tenantId, fulfillmentId, page, pageSize, cancellationToken);
        return result.Status == CommandStatus.Ok ? Results.Ok(PageResponse<HistoryItemView>.Of(result.Value!)) : Problems.For(result);
    }

    private static async Task<IResult> GetForCustomerAsync(HttpContext httpContext, Guid orderId, FulfillmentQueryService service, CancellationToken cancellationToken)
    {
        if (CallerClaims.UserSubjectOf(httpContext.User) is not { } subject)
        {
            return Results.Forbid(authenticationSchemes: [FulfillmentSecuritySetup.CustomerScheme]);
        }

        var result = await service.GetForCustomerAsync(new CustomerCaller(subject), orderId, cancellationToken);
        if (result.Status != CommandStatus.Ok)
        {
            return Problems.For(result);
        }

        httpContext.Response.Headers.ETag = EntityTags.Of(result.Value!.Version);
        return Results.Ok(result.Value);
    }

    private static async Task<IResult> WriteAsync(HttpContext httpContext, Func<MerchantCaller, Task<CommandResult<MerchantFulfillmentView>>> action)
    {
        if (MerchantCallerOf(httpContext) is not { } caller)
        {
            return Results.Forbid(authenticationSchemes: [FulfillmentSecuritySetup.MerchantScheme]);
        }

        return Respond(httpContext, await action(caller));
    }

    private static IResult Respond(HttpContext httpContext, CommandResult<MerchantFulfillmentView> result)
    {
        if (result.Status != CommandStatus.Ok)
        {
            return Problems.For(result);
        }

        httpContext.Response.Headers.ETag = EntityTags.Of(result.Value!.Version);
        return Results.Ok(result.Value);
    }

    /// <summary>The user subject of the validated token and the request's correlation ID; <c>null</c> for anything else.</summary>
    private static MerchantCaller? MerchantCallerOf(HttpContext httpContext) =>
        CallerClaims.UserSubjectOf(httpContext.User) is { } subject && subject.Length <= Domain.Fulfillments.OrderSnapshot.MaxCustomerSubjectLength
            ? new MerchantCaller(subject, CorrelationIdMiddleware.Get(httpContext) ?? Guid.NewGuid().ToString("D"))
            : null;

    private static ValueTask<object?> NoStore(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return next(context);
    }
}

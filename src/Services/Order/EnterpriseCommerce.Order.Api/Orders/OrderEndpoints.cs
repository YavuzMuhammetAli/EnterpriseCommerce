using System.Globalization;
using EnterpriseCommerce.Order.Api.Common;
using EnterpriseCommerce.Order.Api.Hosting;
using EnterpriseCommerce.Order.Api.Security;
using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Application.Orders;
using Microsoft.AspNetCore.Mvc;

namespace EnterpriseCommerce.Order.Api.Orders;

/// <summary>
/// The customer's orders (ORDER_API_CONTRACT.md, ADR-031). Every customer endpoint requires a storefront customer, and
/// an order is always the token subject's own: no route, query or body value names a customer. The one internal
/// endpoint is the fulfillment snapshot for the allow-listed service caller (ADR-038 section 1).
/// </summary>
internal static class OrderEndpoints
{
    public const string OrdersPath = "/api/v1/orders";
    public const string InternalOrdersPath = "/internal/v1/orders";

    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var orders = endpoints.MapGroup(OrdersPath)
            .RequireAuthorization(OrderSecuritySetup.CustomerPolicy)
            .WithRequestSizeLimit()
            .AddEndpointFilter(async (context, next) =>
            {
                // An order is personal data: no shared cache may keep any answer, a problem included.
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return await next(context);
            });

        orders.MapPost("/", CheckoutAsync);
        orders.MapGet("/", ListAsync);
        orders.MapGet("/{orderId:guid}", GetAsync);
        orders.MapPost("/{orderId:guid}/cancel", CancelAsync);
        orders.MapPost("/{orderId:guid}/payment", RequestPaymentAsync);

        // The one internal endpoint (ADR-038 section 1): the allow-listed service caller only, never the Gateway.
        endpoints.MapGroup(InternalOrdersPath)
            .RequireAuthorization(OrderSecuritySetup.FulfillmentSnapshotServicePolicy)
            .WithRequestSizeLimit()
            .AddEndpointFilter(async (context, next) =>
            {
                // The snapshot carries the customer subject: no shared cache may keep any answer, a problem included.
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return await next(context);
            })
            .MapGet("/{orderId:guid}/fulfillment-snapshot", GetFulfillmentSnapshotAsync);

        // The second internal endpoint (ADR-043 section 1): Notification's context of an order in any status.
        endpoints.MapGroup(InternalOrdersPath)
            .RequireAuthorization(OrderSecuritySetup.NotificationContextServicePolicy)
            .WithRequestSizeLimit()
            .AddEndpointFilter(async (context, next) =>
            {
                // The context carries the customer subject: no shared cache may keep any answer, a problem included.
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return await next(context);
            })
            .MapGet("/{orderId:guid}/notification-context", GetNotificationContextAsync);
        return endpoints;
    }

    private static async Task<IResult> CheckoutAsync(HttpContext httpContext, [FromBody] CheckoutRequest request, CheckoutHandler checkout)
    {
        if (httpContext.Request.Headers[IdempotencyKey.HeaderName] is not [{ } key] || !IdempotencyKey.IsValid(key))
        {
            return Problems.Validation(IdempotencyKey.Errors());
        }

        var result = await checkout.CheckoutAsync(Subject(httpContext), key, request.CartVersion, Correlation(httpContext), httpContext.RequestAborted);
        return result.Status switch
        {
            CheckoutStatus.Created => Results.Created(Location(result.Order!), Body(httpContext, result.Order!)),
            CheckoutStatus.Accepted => Results.Accepted(Location(result.Order!), Body(httpContext, result.Order!)),
            CheckoutStatus.Replayed => ReplayAnswer(httpContext, result.Order!),
            CheckoutStatus.Invalid => Problems.Validation(result.Errors!.ToDictionary()),
            CheckoutStatus.IdempotencyKeyReused => Problems.Problem(StatusCodes.Status422UnprocessableEntity, "idempotency-key-reused", "The Idempotency-Key was used for a checkout with another body."),
            CheckoutStatus.CartVersionMismatch => Problems.Problem(
                StatusCodes.Status409Conflict, "cart-version-mismatch", "Your cart changed after you reviewed it. Review it again and check out its current version.",
                ("currentVersion", result.CurrentVersion)),
            CheckoutStatus.CartEmpty => Problems.Problem(StatusCodes.Status422UnprocessableEntity, "cart-empty", "Your cart is empty."),
            CheckoutStatus.CartHasUnavailableItems => Problems.Problem(
                StatusCodes.Status409Conflict, "cart-has-unavailable-items", "Your cart holds items that are not available. Remove them, or refresh your cart.",
                ("itemIds", result.ItemIds)),
            CheckoutStatus.ItemsUnavailable => Problems.Problem(
                StatusCodes.Status422UnprocessableEntity, "items-unavailable", "Some items of your cart are no longer sold.",
                ("itemIds", result.ItemIds)),
            CheckoutStatus.PriceChanged => Problems.Problem(
                StatusCodes.Status409Conflict, "price-changed", "Some prices changed. Refresh your cart to review the new prices, then check out again.",
                ("changes", result.Changes!.Select(change => new
                {
                    itemId = change.ItemId,
                    previousUnitPrice = new MoneyResponse(change.PreviousUnitPrice.Amount, change.PreviousUnitPrice.Currency),
                    unitPrice = new MoneyResponse(change.UnitPrice.Amount, change.UnitPrice.Currency),
                }).ToList())),
            CheckoutStatus.CartAlreadyCheckedOut => Problems.Problem(
                StatusCodes.Status409Conflict, "cart-already-checked-out", "An order was already created from this version of your cart.",
                ("orderId", result.ExistingOrderId)),
            CheckoutStatus.CartUnavailable => Unavailable(httpContext, "cart-unavailable", "Your cart could not be read right now. Try again later."),
            CheckoutStatus.CatalogUnavailable => Unavailable(httpContext, "catalog-unavailable", "The products could not be checked right now. Try again later."),
            _ => throw new InvalidOperationException($"No answer is defined for {result.Status}."),
        };
    }

    private static async Task<IResult> ListAsync(HttpContext httpContext, int? page, int? pageSize, IOrderQueries queries)
    {
        if (!PageRequest.TryCreate(page, pageSize, out var request, out var errors))
        {
            return Problems.Validation(errors.ToDictionary());
        }

        var result = await queries.ListAsync(Subject(httpContext), request, httpContext.RequestAborted);
        return Results.Ok(new OrderPageResponse(
            [.. result.Items.Select(item => new OrderSummaryResponse(
                item.Id, item.OrderNumber, item.Status.ToString(), item.MerchantTenantId, new MoneyResponse(item.Total, item.Currency), item.LineCount, item.CreatedAt, item.UpdatedAt))],
            result.PageNumber,
            result.PageSize,
            result.TotalCount));
    }

    private static async Task<IResult> GetAsync(HttpContext httpContext, Guid orderId, IOrderQueries queries) =>
        await queries.GetAsync(Subject(httpContext), orderId, httpContext.RequestAborted) is { } view
            ? Results.Ok(Body(httpContext, view))
            : NotFound();

    private static async Task<IResult> GetFulfillmentSnapshotAsync(HttpContext httpContext, Guid orderId, IOrderQueries queries)
    {
        var result = await queries.GetFulfillmentSnapshotAsync(orderId, httpContext.RequestAborted);
        return result.Outcome switch
        {
            FulfillmentSnapshotOutcome.Found => Results.Ok(FulfillmentSnapshotResponse.From(result.Snapshot!)),
            FulfillmentSnapshotOutcome.NotFound => Problems.Problem(StatusCodes.Status404NotFound, "order-not-found", "The order does not exist."),
            FulfillmentSnapshotOutcome.NotConfirmed => Problems.Problem(
                StatusCodes.Status409Conflict, "order-not-confirmed", "The order is not confirmed: it has no fulfillment snapshot."),
            _ => throw new InvalidOperationException($"No answer is defined for {result.Outcome}."),
        };
    }

    private static async Task<IResult> GetNotificationContextAsync(HttpContext httpContext, Guid orderId, IOrderQueries queries)
    {
        var view = await queries.GetNotificationContextAsync(orderId, httpContext.RequestAborted);
        return view is null
            ? Problems.Problem(StatusCodes.Status404NotFound, "order-not-found", "The order does not exist.")
            : Results.Ok(NotificationContextResponse.From(view));
    }

    private static async Task<IResult> CancelAsync(HttpContext httpContext, Guid orderId, CancelOrderHandler handler)
    {
        var result = await handler.CancelAsync(Subject(httpContext), orderId, Correlation(httpContext), httpContext.RequestAborted);
        return result.Status switch
        {
            CancelStatus.Cancelled => Results.Ok(Body(httpContext, result.Order!)),
            CancelStatus.NotFound => NotFound(),
            CancelStatus.NotCancellable => Problems.Problem(
                StatusCodes.Status409Conflict, "order-not-cancellable", "This order cannot be cancelled in its current status.",
                ("status", result.CurrentStatus?.ToString())),
            _ => throw new InvalidOperationException($"No answer is defined for {result.Status}."),
        };
    }

    private static async Task<IResult> RequestPaymentAsync(HttpContext httpContext, Guid orderId, [FromBody] PaymentRequestBody request, RequestPaymentHandler handler)
    {
        var result = await handler.RequestAsync(Subject(httpContext), orderId, request.PaymentMethod, Correlation(httpContext), httpContext.RequestAborted);
        return result.Status switch
        {
            RequestPaymentStatus.Requested => Results.Accepted(Location(result.Order!), Body(httpContext, result.Order!)),
            RequestPaymentStatus.Invalid => Problems.Validation(new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["paymentMethod"] = ["The payment method is a synthetic token: 1 to 64 of a-z, 0-9 and '-'. Card data is never accepted."],
            }),
            RequestPaymentStatus.NotFound => NotFound(),
            RequestPaymentStatus.NotPayable => Problems.Problem(
                StatusCodes.Status409Conflict, "order-not-payable", "This order cannot be paid in its current status.",
                ("status", result.CurrentStatus?.ToString())),
            RequestPaymentStatus.DifferentMethod => Problems.Problem(
                StatusCodes.Status409Conflict, "payment-already-requested", "A payment was already requested for this order with another payment method."),
            RequestPaymentStatus.WindowElapsed => Problems.Problem(
                StatusCodes.Status409Conflict, "payment-window-elapsed", "The payment window of this order has passed."),
            _ => throw new InvalidOperationException($"No answer is defined for {result.Status}."),
        };
    }

    private static IResult ReplayAnswer(HttpContext httpContext, OrderView order)
    {
        httpContext.Response.Headers.Location = Location(order);
        return Results.Ok(Body(httpContext, order));
    }

    private static IResult NotFound() =>
        Problems.Problem(StatusCodes.Status404NotFound, "order-not-found", "You have no such order.");

    private static IResult Unavailable(HttpContext httpContext, string code, string title)
    {
        httpContext.Response.Headers.RetryAfter = "5";
        return Problems.Problem(StatusCodes.Status503ServiceUnavailable, code, title);
    }

    private static string Location(OrderView order) => $"{OrdersPath}/{order.Id:D}";

    /// <summary>The response body, with the order's entity tag on the response.</summary>
    private static OrderResponse Body(HttpContext httpContext, OrderView view)
    {
        httpContext.Response.Headers.ETag = $"\"{view.Version.ToString(CultureInfo.InvariantCulture)}\"";
        return OrderResponse.From(view);
    }

    /// <summary>The caller's subject. The customer policy has already required it, so it is never missing here.</summary>
    private static string Subject(HttpContext httpContext) =>
        OrderSecuritySetup.CustomerSubjectOf(httpContext.User, httpContext.RequestServices.GetRequiredService<CustomerAudiences>().Values)
        ?? throw new InvalidOperationException("The customer policy admitted a caller without a customer subject.");

    private static string Correlation(HttpContext httpContext) =>
        CorrelationIdMiddleware.Get(httpContext) ?? throw new InvalidOperationException("The correlation ID middleware has not run.");
}

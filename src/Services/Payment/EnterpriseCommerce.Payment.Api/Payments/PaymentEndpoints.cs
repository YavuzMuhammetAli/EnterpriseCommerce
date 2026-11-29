using System.Globalization;
using EnterpriseCommerce.BuildingBlocks.Authentication;
using EnterpriseCommerce.Payment.Api.Common;
using EnterpriseCommerce.Payment.Api.Hosting;
using EnterpriseCommerce.Payment.Api.Security;
using EnterpriseCommerce.Payment.Application.Payments;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;

namespace EnterpriseCommerce.Payment.Api.Payments;

/// <summary>
/// The Payment API (PAYMENT_API_CONTRACT.md): the internal creation for the allow-listed service client, and the
/// customer's read of their own payment. No endpoint confirms, cancels or refunds a payment, and no answer carries a
/// provider internal. Every answer is personal or financial data: <c>Cache-Control: no-store</c>.
/// </summary>
internal static class PaymentEndpoints
{
    public const string PaymentsPath = "/api/v1/payments";
    public const string InternalPaymentsPath = "/internal/v1/payments";

    public static IEndpointRouteBuilder MapPaymentEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGroup(InternalPaymentsPath)
            .RequireAuthorization(PaymentSecuritySetup.PaymentServicePolicy)
            .WithRequestSizeLimit()
            .AddEndpointFilter(NoStore)
            .MapPost("/", CreateAsync);

        endpoints.MapGroup(PaymentsPath)
            .RequireAuthorization(PaymentSecuritySetup.CustomerPolicy)
            .WithRequestSizeLimit()
            .AddEndpointFilter(NoStore)
            .MapGet("/{paymentId:guid}", GetAsync);
        return endpoints;
    }

    private static async ValueTask<object?> NoStore(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return await next(context);
    }

    private static async Task<IResult> CreateAsync(HttpContext httpContext, [FromBody] CreatePaymentRequest request, CreatePaymentHandler handler)
    {
        if (CallerClaims.ServiceClientOf(httpContext.User) is not { } client)
        {
            return Results.Forbid(authenticationSchemes: [JwtBearerDefaults.AuthenticationScheme]);
        }

        if (httpContext.Request.Headers[IdempotencyKey.HeaderName] is not [{ } key] || !IdempotencyKey.IsValid(key))
        {
            return Problems.Validation(IdempotencyKey.Errors());
        }

        var result = await handler.CreateAsync(
            new CreatePaymentCommand(
                client,
                key,
                Correlation(httpContext),
                request.OrderId,
                request.TenantId,
                request.OrderNumber,
                request.CustomerSubject,
                request.Amount?.Amount,
                request.Amount?.Currency,
                request.PayBy,
                request.PaymentMethod),
            httpContext.RequestAborted);
        return result.Status switch
        {
            CreatePaymentStatus.Created => Results.Created($"{PaymentsPath}/{result.Payment!.Id:D}", Body(httpContext, result.Payment!, withHistory: false)),
            CreatePaymentStatus.Replayed => Replay(httpContext, result.Payment!),
            CreatePaymentStatus.Invalid => Problems.Validation(result.Errors!.ToDictionary()),
            CreatePaymentStatus.IdempotencyKeyReused => Problems.Problem(StatusCodes.Status422UnprocessableEntity, "idempotency-key-reused", "The Idempotency-Key was used for a payment with another body."),
            CreatePaymentStatus.PaymentExists => Problems.Problem(
                StatusCodes.Status409Conflict, "payment-exists", "The order already has a payment.", ("paymentId", result.ExistingPaymentId)),
            CreatePaymentStatus.OrderClosed => Problems.Problem(StatusCodes.Status409Conflict, "order-closed", "The order is closed: no payment is collected for it."),
            CreatePaymentStatus.PaymentWindowElapsed => Problems.Problem(StatusCodes.Status409Conflict, "payment-window-elapsed", "The payment deadline has passed."),
            _ => throw new InvalidOperationException($"No answer is defined for {result.Status}."),
        };
    }

    private static async Task<IResult> GetAsync(HttpContext httpContext, Guid paymentId, IPaymentQueries queries)
    {
        var subject = PaymentSecuritySetup.CustomerSubjectOf(httpContext.User, httpContext.RequestServices.GetRequiredService<CustomerAudiences>().Values)
            ?? throw new InvalidOperationException("The customer policy admitted a caller without a customer subject.");

        // Another customer's payment is not found, exactly like an unknown one.
        return await queries.GetForCustomerAsync(subject, paymentId, httpContext.RequestAborted) is { } view
            ? Results.Ok(Body(httpContext, view, withHistory: true))
            : Problems.Problem(StatusCodes.Status404NotFound, "payment-not-found", "You have no such payment.");
    }

    private static IResult Replay(HttpContext httpContext, PaymentView view)
    {
        httpContext.Response.Headers.Location = $"{PaymentsPath}/{view.Id:D}";
        return Results.Ok(Body(httpContext, view, withHistory: false));
    }

    /// <summary>The response body, with the payment's entity tag on the response.</summary>
    private static PaymentResponse Body(HttpContext httpContext, PaymentView view, bool withHistory)
    {
        httpContext.Response.Headers.ETag = $"\"{view.Version.ToString(CultureInfo.InvariantCulture)}\"";
        return PaymentResponse.From(view, withHistory);
    }

    private static string Correlation(HttpContext httpContext) =>
        CorrelationIdMiddleware.Get(httpContext) ?? throw new InvalidOperationException("The correlation ID middleware has not run.");
}

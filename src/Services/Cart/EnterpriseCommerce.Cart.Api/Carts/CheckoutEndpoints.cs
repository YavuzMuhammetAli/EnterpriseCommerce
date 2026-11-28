using System.Text.Json.Serialization;
using EnterpriseCommerce.Cart.Api.Common;
using EnterpriseCommerce.Cart.Api.Hosting;
using EnterpriseCommerce.Cart.Api.Security;
using EnterpriseCommerce.Cart.Application.Carts;
using EnterpriseCommerce.Cart.Application.Common;
using EnterpriseCommerce.Cart.Domain.Carts;
using Microsoft.AspNetCore.Mvc;

namespace EnterpriseCommerce.Cart.Api.Carts;

/// <summary><c>POST /internal/v1/cart/checkout-snapshots</c> (CART_API_CONTRACT.md section 11.1).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CheckoutSnapshotRequest(string? CustomerSubject, int? CartVersion);

/// <summary><c>POST /internal/v1/cart/checkout-completions</c> (section 11.2).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CheckoutCompletionRequest(string? CustomerSubject, Guid? CartId, int? CartVersion);

internal sealed record CheckoutCompletionResponse(string Outcome);

/// <summary>
/// The internal checkout hand-off for Order (ADR-032): an allow-listed service client names the customer in the body,
/// never in the URL, and the allow-list is the authorization. The Gateway never routes <c>/internal/**</c>.
/// </summary>
internal static class CheckoutEndpoints
{
    public static IEndpointRouteBuilder MapCheckoutEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var checkout = endpoints.MapGroup("/internal/v1/cart")
            .RequireAuthorization(CartSecuritySetup.CheckoutServicePolicy)
            .WithRequestSizeLimit()
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return await next(context);
            });

        checkout.MapPost("/checkout-snapshots", SnapshotAsync);
        checkout.MapPost("/checkout-completions", CompleteAsync);
        return endpoints;
    }

    private static async Task<IResult> SnapshotAsync(HttpContext httpContext, [FromBody] CheckoutSnapshotRequest request, CartCheckout checkout)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        ValidateSubject(request.CustomerSubject, errors);
        ValidateVersion(request.CartVersion, errors);
        if (errors.Count > 0)
        {
            return Problems.For(new CartCommandResult(CartStatus.Invalid, Errors: errors));
        }

        var result = await checkout.SnapshotAsync(request.CustomerSubject!, request.CartVersion!.Value, httpContext.RequestAborted);
        return result.Status switch
        {
            CheckoutSnapshotStatus.Snapshot => Results.Ok(Body(httpContext, result.Cart!)),
            CheckoutSnapshotStatus.VersionMismatch => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "The cart is at another version.",
                type: Problems.TypeBase + "cart-version-mismatch",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["currentVersion"] = result.CurrentVersion }),
            CheckoutSnapshotStatus.Empty => Results.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "The customer has no cart with items.",
                type: Problems.TypeBase + "cart-empty"),
            _ => throw new InvalidOperationException($"No answer is defined for {result.Status}."),
        };
    }

    private static async Task<IResult> CompleteAsync(HttpContext httpContext, [FromBody] CheckoutCompletionRequest request, CartCheckout checkout)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        ValidateSubject(request.CustomerSubject, errors);
        ValidateVersion(request.CartVersion, errors);
        if (request.CartId is not { } cartId || cartId == Guid.Empty)
        {
            errors["cartId"] = ["The cart ID is required."];
        }

        if (errors.Count > 0)
        {
            return Problems.For(new CartCommandResult(CartStatus.Invalid, Errors: errors));
        }

        var outcome = await checkout.CompleteAsync(request.CustomerSubject!, request.CartId!.Value, request.CartVersion!.Value, httpContext.RequestAborted);
        return Results.Ok(new CheckoutCompletionResponse(outcome switch
        {
            CheckoutCompletionOutcome.Cleared => "cleared",
            CheckoutCompletionOutcome.CartChanged => "cartChanged",
            CheckoutCompletionOutcome.NoCart => "noCart",
            _ => throw new InvalidOperationException($"No answer is defined for {outcome}."),
        }));
    }

    private static void ValidateSubject(string? subject, Dictionary<string, string[]> errors)
    {
        if (!CustomerSubject.IsValid(subject))
        {
            errors["customerSubject"] = [$"The customer subject is required: 1 to {CustomerSubject.MaxLength} characters without control characters or surrounding white space."];
        }
    }

    private static void ValidateVersion(int? version, Dictionary<string, string[]> errors)
    {
        if (version is not >= 1)
        {
            errors["cartVersion"] = ["The cart version is required: a whole number of at least 1."];
        }
    }

    /// <summary>The cart representation of <c>GET /api/v1/cart</c>, with its entity tag.</summary>
    private static CartResponse Body(HttpContext httpContext, CartView view)
    {
        var services = httpContext.RequestServices;
        var body = CartResponse.From(
            view,
            services.GetRequiredService<TimeProvider>().GetUtcNow(),
            services.GetRequiredService<CartPricingSettings>().StaleAfter,
            services.GetRequiredService<CartLifecycleSettings>().InactiveCartRetention);
        httpContext.Response.Headers.ETag = EntityTags.For(body.Version);
        return body;
    }
}

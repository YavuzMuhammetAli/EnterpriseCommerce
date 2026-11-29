using System.Globalization;
using System.Text.Json;
using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Checkout;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Order.Infrastructure.ServiceClients;

/// <summary>
/// Payment's internal payment creation (PAYMENT_API_CONTRACT.md section 3), and the classification of every answer into
/// the saga's outcomes (ADR-035 section 3).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Accepted: <c>201</c> or <c>200</c> with a payment of this order.</item>
/// <item>A definitive refusal, nothing created: <c>409 payment-window-elapsed</c>, <c>409 order-closed</c>.</item>
/// <item>A defect, which a retry cannot fix: <c>400</c>, <c>422 idempotency-key-reused</c>, <c>409 payment-exists</c>
/// (another key created the order's payment, impossible with the deterministic key), an answer for another order.</item>
/// <item>Transient, retried with the identical request: no answer, <c>5xx</c>, <c>429</c>, <c>401</c>, <c>403</c>,
/// <c>404</c> and a malformed <c>2xx</c>. A timeout is never interpreted: the repeated call's answer is the truth.</item>
/// </list>
/// </remarks>
internal sealed partial class PaymentClient(
    HttpClient httpClient,
    OrderServiceTokenProvider tokens,
    IOptions<ServiceClientOptions> client,
    IOptions<PaymentEndpointOptions> endpoint,
    ILogger<PaymentClient> logger) : IPaymentClient
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/payment/";

    public async Task<PaymentCreateOutcome> CreateAsync(PaymentCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var started = OrderMetrics.Start();
        var body = new
        {
            orderId = request.OrderId,
            tenantId = request.TenantId,
            orderNumber = request.OrderNumber,
            customerSubject = request.CustomerSubject,
            amount = new { amount = request.Amount, currency = request.Currency },
            payBy = request.PayBy.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            paymentMethod = request.PaymentMethod,
        };
        using var response = await ServiceHttpCaller.SendAsync(
            httpClient, tokens, PaymentEndpointOptions.Scope, endpoint.Value.BaseAddress, client.Value.IsSpecified, HttpMethod.Post,
            "internal/v1/payments", body,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = request.IdempotencyKey }, request.CorrelationId, cancellationToken);

        PaymentCreateOutcome outcome = response switch
        {
            { Failure: not CallFailure.None } => new PaymentCreateOutcome.Failed(StepFailure.Transient(Category(response.Failure))),
            { Status: 200 or 201 } => PaymentOf(response.Body, request.OrderId),
            { Status: 409 } when response.ProblemType == TypeBase + "payment-window-elapsed" => new PaymentCreateOutcome.Refused(PaymentRefusal.WindowElapsed),
            { Status: 409 } when response.ProblemType == TypeBase + "order-closed" => new PaymentCreateOutcome.Refused(PaymentRefusal.OrderClosed),
            { Status: 409 } when response.ProblemType == TypeBase + "payment-exists" => new PaymentCreateOutcome.Failed(StepFailure.Defect("payment-exists")),
            { Status: 422 } when response.ProblemType == TypeBase + "idempotency-key-reused" => new PaymentCreateOutcome.Failed(StepFailure.Defect("idempotency-key-reused")),
            _ => new PaymentCreateOutcome.Failed(ByStatus(response.Status)),
        };

        var label = outcome switch
        {
            PaymentCreateOutcome.Accepted => "accepted",
            PaymentCreateOutcome.Refused { Reason: var reason } => reason == PaymentRefusal.WindowElapsed ? "window_elapsed" : "order_closed",
            PaymentCreateOutcome.Failed { Failure: var failure } => failure.Category,
            _ => "unknown",
        };
        OrderMetrics.RecordDependency("payment", "create", label, OrderMetrics.Since(started));
        if (outcome is PaymentCreateOutcome.Failed)
        {
            LogNoDefinitiveAnswer(logger, label, response.Status);
        }

        return outcome;
    }

    /// <summary>The payment of the answer, or a failure when the body is not its documented shape or names another order.</summary>
    internal static PaymentCreateOutcome PaymentOf(JsonDocument? body, Guid orderId)
    {
        if (body?.RootElement is not { ValueKind: JsonValueKind.Object } root
            || !Json.TryGuid(root, "id", out var paymentId)
            || !Json.TryGuid(root, "orderId", out var answeredOrder))
        {
            return new PaymentCreateOutcome.Failed(StepFailure.Transient("malformed-answer"));
        }

        return answeredOrder == orderId
            ? new PaymentCreateOutcome.Accepted(paymentId)
            : new PaymentCreateOutcome.Failed(StepFailure.Defect("payment-of-another-order"));
    }

    private static string Category(CallFailure failure) => failure switch
    {
        CallFailure.NotConfigured => "not-configured",
        CallFailure.NoToken => "no-token",
        CallFailure.Timeout => "timeout",
        _ => "unreachable",
    };

    private static StepFailure ByStatus(int status) => status switch
    {
        >= 500 => StepFailure.Transient("server-error"),
        429 => StepFailure.Transient("throttled"),
        401 or 403 => StepFailure.Transient("unauthorized"),
        404 => StepFailure.Transient("route-not-found"),
        400 => StepFailure.Defect("request-refused"),
        _ => StepFailure.Defect("unexpected-status"),
    };

    [LoggerMessage(EventId = 5125, Level = LogLevel.Warning, Message = "Payment create gave no definitive answer ({Outcome}, HTTP {StatusCode}); the saga decides")]
    private static partial void LogNoDefinitiveAnswer(ILogger logger, string outcome, int statusCode);
}

using System.Text.Json;
using EnterpriseCommerce.Order.Application.Checkout;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Order.Infrastructure.ServiceClients;

/// <summary>
/// Inventory's internal reservation API (INVENTORY_API_CONTRACT.md section 7), and the classification of every answer
/// into the saga's outcomes (ADR-031 section 6).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A definitive refusal: <c>409 insufficient-stock</c>, <c>422 inventory-item-not-found</c>. Nothing was reserved.</item>
/// <item>A defect, which a retry cannot fix: <c>400</c>, <c>422 idempotency-key-reused</c>, a release answered
/// <c>404</c> or <c>409 reservation-committed</c>, an unknown status in an answer.</item>
/// <item>Transient, retried with the identical request: no answer (a timeout, a transport error), <c>5xx</c>,
/// <c>429</c>, <c>401</c> and <c>403</c> (configuration, which an operator fixes), and a malformed <c>2xx</c>. A
/// timeout is never interpreted: the repeated call's answer is the truth.</item>
/// </list>
/// </remarks>
internal sealed partial class InventoryReservationClient(
    HttpClient httpClient,
    OrderServiceTokenProvider tokens,
    IOptions<ServiceClientOptions> client,
    IOptions<InventoryEndpointOptions> endpoint,
    ILogger<InventoryReservationClient> logger) : IInventoryReservationClient
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/inventory/";

    public async Task<ReservationOutcome> CreateAsync(
        Guid tenantId,
        string idempotencyKey,
        IReadOnlyList<ReservationRequestLine> lines,
        string reference,
        int expiresInSeconds,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var started = OrderMetrics.Start();
        var body = new
        {
            lines = lines.Select(line => new { variantId = line.VariantId, quantity = line.Quantity }).ToArray(),
            reference,
            expiresInSeconds,
        };
        using var response = await ServiceHttpCaller.SendAsync(
            httpClient, tokens, InventoryEndpointOptions.Scope, endpoint.Value.BaseAddress, client.Value.IsSpecified, HttpMethod.Post,
            $"internal/v1/inventory/tenants/{tenantId:D}/reservations", body,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Idempotency-Key"] = idempotencyKey }, correlationId, cancellationToken);

        ReservationOutcome outcome = response switch
        {
            { Failure: not CallFailure.None } => Transient(response.Failure),
            { Status: 200 or 201 } => Reservation(response.Body) is { } reservation
                ? new ReservationOutcome.Obtained(reservation)
                : new ReservationOutcome.Failed(StepFailure.Transient("malformed-answer")),
            { Status: 409 } when response.ProblemType == TypeBase + "insufficient-stock" => new ReservationOutcome.Refused(CheckoutFailureReason.InsufficientStock),
            { Status: 422 } when response.ProblemType == TypeBase + "inventory-item-not-found" => new ReservationOutcome.Refused(CheckoutFailureReason.ItemNotStocked),
            { Status: 422 } when response.ProblemType == TypeBase + "idempotency-key-reused" => new ReservationOutcome.Failed(StepFailure.Defect("idempotency-key-reused")),
            _ => new ReservationOutcome.Failed(ByStatus(response.Status)),
        };

        Record("create", outcome switch
        {
            ReservationOutcome.Obtained => "obtained",
            ReservationOutcome.Refused => "refused",
            ReservationOutcome.Failed { Failure: var failure } => failure.Category,
            _ => "unknown",
        }, started, response);
        return outcome;
    }

    public async Task<ReleaseOutcome> ReleaseAsync(Guid tenantId, Guid reservationId, string correlationId, CancellationToken cancellationToken)
    {
        var started = OrderMetrics.Start();
        using var response = await ServiceHttpCaller.SendAsync(
            httpClient, tokens, InventoryEndpointOptions.Scope, endpoint.Value.BaseAddress, client.Value.IsSpecified, HttpMethod.Post,
            $"internal/v1/inventory/tenants/{tenantId:D}/reservations/{reservationId:D}/release", null, null, correlationId, cancellationToken);

        ReleaseOutcome outcome = response switch
        {
            { Failure: not CallFailure.None } => new ReleaseOutcome.Failed(StepFailure.Transient(Category(response.Failure))),
            { Status: 200 } => Reservation(response.Body) is { } reservation && reservation.ReservationId == reservationId
                ? new ReleaseOutcome.Ended(reservation.Status, reservation.Version)
                : new ReleaseOutcome.Failed(StepFailure.Transient("malformed-answer")),
            { Status: 404 } when response.ProblemType == TypeBase + "reservation-not-found" => new ReleaseOutcome.Failed(StepFailure.Defect("reservation-not-found")),
            { Status: 409 } when response.ProblemType == TypeBase + "reservation-committed" => new ReleaseOutcome.Failed(StepFailure.Defect("reservation-committed")),
            _ => new ReleaseOutcome.Failed(ByStatus(response.Status)),
        };

        Record("release", outcome switch
        {
            ReleaseOutcome.Ended { Status: var status } => status.ToString().ToLowerInvariant(),
            ReleaseOutcome.Failed { Failure: var failure } => failure.Category,
            _ => "unknown",
        }, started, response);
        return outcome;
    }

    public async Task<CommitOutcome> CommitAsync(Guid tenantId, Guid reservationId, string correlationId, CancellationToken cancellationToken)
    {
        var started = OrderMetrics.Start();
        using var response = await ServiceHttpCaller.SendAsync(
            httpClient, tokens, InventoryEndpointOptions.Scope, endpoint.Value.BaseAddress, client.Value.IsSpecified, HttpMethod.Post,
            $"internal/v1/inventory/tenants/{tenantId:D}/reservations/{reservationId:D}/commit", null, null, correlationId, cancellationToken);

        CommitOutcome outcome = response switch
        {
            { Failure: not CallFailure.None } => new CommitOutcome.Failed(StepFailure.Transient(Category(response.Failure))),
            { Status: 200 } => Reservation(response.Body) is { ReservationId: var id, Status: ReservationState.Committed } reservation && id == reservationId
                ? new CommitOutcome.Committed(reservation.Version)
                : new CommitOutcome.Failed(StepFailure.Transient("malformed-answer")),
            { Status: 409 } when response.ProblemType == TypeBase + "reservation-expired" => new CommitOutcome.Ended(ReservationState.Expired),
            { Status: 409 } when response.ProblemType == TypeBase + "reservation-released" => new CommitOutcome.Ended(ReservationState.Released),
            { Status: 404 } when response.ProblemType == TypeBase + "reservation-not-found" => new CommitOutcome.Failed(StepFailure.Defect("reservation-not-found")),
            _ => new CommitOutcome.Failed(ByStatus(response.Status)),
        };

        Record("commit", outcome switch
        {
            CommitOutcome.Committed => "committed",
            CommitOutcome.Ended { Status: var status } => status.ToString().ToLowerInvariant(),
            CommitOutcome.Failed { Failure: var failure } => failure.Category,
            _ => "unknown",
        }, started, response);
        return outcome;
    }

    /// <summary>The reservation representation, or <c>null</c> when the body is not its documented shape.</summary>
    internal static ReservationRecord? Reservation(JsonDocument? body)
    {
        if (body?.RootElement is not { ValueKind: JsonValueKind.Object } root
            || !Json.TryGuid(root, "id", out var id)
            || !Json.TryString(root, "status", out var statusText)
            || !Json.TryTimestamp(root, "expiresAt", out var expiresAt)
            || !Json.TryLong(root, "version", out var version)
            || !root.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var status = statusText switch
        {
            "Active" => ReservationState.Active,
            "Committed" => ReservationState.Committed,
            "Released" => ReservationState.Released,
            "Expired" => ReservationState.Expired,

            // An open set: an unknown status is never mapped to a known one, and never treated as active.
            _ => ReservationState.Unknown,
        };
        if (status == ReservationState.Unknown)
        {
            return null;
        }

        var mapped = new List<ReservationLineRecord>();
        foreach (var line in lines.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Object
                || !Json.TryGuid(line, "variantId", out var variantId)
                || !Json.TryGuid(line, "inventoryItemId", out var itemId)
                || !Json.TryInt(line, "quantity", out var quantity))
            {
                return null;
            }

            mapped.Add(new ReservationLineRecord(variantId, itemId, quantity));
        }

        return new ReservationRecord(id, status, expiresAt, version, mapped);
    }

    private static ReservationOutcome Transient(CallFailure failure) => new ReservationOutcome.Failed(StepFailure.Transient(Category(failure)));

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

    private void Record(string operation, string outcome, long started, ServiceResponse response)
    {
        OrderMetrics.RecordDependency("inventory", operation, outcome, OrderMetrics.Since(started));
        if (response.Failure != CallFailure.None || response.Status >= 500 || response.Status is 401 or 403 or 404 or 429 or 400)
        {
            LogNoDefinitiveAnswer(logger, operation, outcome, response.Status);
        }
    }

    [LoggerMessage(EventId = 5120, Level = LogLevel.Warning, Message = "Inventory {Operation} gave no definitive answer ({Outcome}, HTTP {StatusCode}); the saga decides")]
    private static partial void LogNoDefinitiveAnswer(ILogger logger, string operation, string outcome, int statusCode);
}

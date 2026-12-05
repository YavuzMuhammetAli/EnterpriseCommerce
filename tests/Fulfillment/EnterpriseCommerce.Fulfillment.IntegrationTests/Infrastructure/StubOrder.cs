using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

/// <summary>
/// Order's internal fulfillment snapshot and Identity's token endpoint, behind every HTTP client of the host, routed by
/// host name. The answers have the real contract shape (ORDER_API_CONTRACT.md section 8), which Order's own suite pins
/// against the real endpoint. Each order's answer can be set, failed or stalled on demand, and every call is recorded.
/// </summary>
public sealed class StubOrder : HttpMessageHandler
{
    public static readonly Uri OrderAddress = new("https://order.test/");
    public static readonly Uri TokenEndpoint = new("https://identity.test/connect/token");
    private const string TypeBase = "https://errors.enterprisecommerce.example/order/";

    private readonly ConcurrentDictionary<Guid, Func<HttpResponseMessage>> _answers = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<Func<HttpResponseMessage>>> _faults = new();
    private int _tokenRequests;

    /// <summary>Every snapshot call, in order: the order, the correlation header and whether a bearer token was sent.</summary>
    public ConcurrentQueue<(Guid OrderId, string? CorrelationId, string? Scheme)> Calls { get; } = new();

    public int TokenRequests => Volatile.Read(ref _tokenRequests);

    /// <summary>The scope of every token request, as the form carried it.</summary>
    public ConcurrentQueue<string?> TokenScopes { get; } = new();

    /// <summary>Awaited before a snapshot answer is returned: a test closes or requeues the intake while the call is in flight.</summary>
    public Func<Guid, Task>? WhileCalling { get; set; }

    /// <summary>When set, the token endpoint answers this status instead of a token.</summary>
    public HttpStatusCode? RefuseTokens { get; set; }

    public int CallsOf(Guid orderId) => Calls.Count(call => call.OrderId == orderId);

    /// <summary>The documented snapshot body of a confirmed order.</summary>
    public static JsonObject SnapshotBody(Guid orderId, Guid tenantId, string customer = "customer-subject-1", string orderNumber = "EC-0000000042", int lines = 2) => new()
    {
        ["orderId"] = orderId.ToString("D"),
        ["tenantId"] = tenantId.ToString("D"),
        ["orderNumber"] = orderNumber,
        ["customerSubject"] = customer,
        ["currency"] = "EUR",
        ["confirmedAtUtc"] = "2026-12-05T10:00:03+00:00",
        ["orderVersion"] = 5,
        ["lines"] = new JsonArray([.. Enumerable.Range(1, lines).Select(number => (JsonNode)new JsonObject
        {
            ["lineNumber"] = number,
            ["productId"] = Guid.CreateVersion7().ToString("D"),
            ["variantId"] = Guid.CreateVersion7().ToString("D"),
            ["sku"] = $"SKU-{number}",
            ["name"] = $"Product {number}",
            ["options"] = new JsonArray(new JsonObject { ["key"] = "size", ["value"] = "M" }),
            ["quantity"] = number,
        })]),
    };

    /// <summary>Answers <c>200</c> with the snapshot, whenever the order is asked for.</summary>
    public void Confirmed(Guid orderId, JsonObject snapshot) => _answers[orderId] = () => Json(HttpStatusCode.OK, snapshot);

    /// <summary>Answers a documented problem: <c>404 order-not-found</c> or <c>409 order-not-confirmed</c>.</summary>
    public void Problem(Guid orderId, HttpStatusCode status, string code) => _answers[orderId] = () => ProblemResponse(status, TypeBase + code);

    /// <summary>Answers a bare status, with no body, whenever the order is asked for.</summary>
    public void Status(Guid orderId, HttpStatusCode status) => _answers[orderId] = () => new HttpResponseMessage(status);

    /// <summary>Fails the next call of the order with a status, then answers as configured.</summary>
    public void FailNext(Guid orderId, HttpStatusCode status) =>
        _faults.GetOrAdd(orderId, _ => new()).Enqueue(() => new HttpResponseMessage(status));

    /// <summary>Fails the next call of the order as an unreachable service, then answers as configured.</summary>
    public void DropNext(Guid orderId) =>
        _faults.GetOrAdd(orderId, _ => new()).Enqueue(() => throw new HttpRequestException("The stubbed Order is unreachable."));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.Host == "identity.test")
        {
            Interlocked.Increment(ref _tokenRequests);
            var form = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            TokenScopes.Enqueue(form.Split('&').Select(pair => pair.Split('=')).Where(pair => pair[0] == "scope").Select(pair => Uri.UnescapeDataString(pair[1])).FirstOrDefault());
            return RefuseTokens is { } refused
                ? new HttpResponseMessage(refused)
                : Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = "test-service-token", ["token_type"] = "Bearer", ["expires_in"] = 300 });
        }

        const string Marker = "/internal/v1/orders/";
        if (uri.Host != "order.test" || !uri.AbsolutePath.StartsWith(Marker, StringComparison.Ordinal) || !uri.AbsolutePath.EndsWith("/fulfillment-snapshot", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }

        var orderId = Guid.Parse(uri.AbsolutePath[Marker.Length..^"/fulfillment-snapshot".Length]);
        Calls.Enqueue((orderId, request.Headers.TryGetValues("X-Correlation-ID", out var values) ? values.Single() : null, request.Headers.Authorization?.Scheme));
        if (WhileCalling is { } hook)
        {
            await hook(orderId);
        }

        if (_faults.TryGetValue(orderId, out var faults) && faults.TryDequeue(out var fault))
        {
            return fault();
        }

        return _answers.TryGetValue(orderId, out var answer) ? answer() : ProblemResponse(HttpStatusCode.NotFound, TypeBase + "order-not-found");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage ProblemResponse(HttpStatusCode status, string type) =>
        new(status) { Content = new StringContent(new JsonObject { ["type"] = type, ["title"] = "stub", ["status"] = (int)status }.ToJsonString(), Encoding.UTF8, "application/problem+json") };
}

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

/// <summary>
/// Order's internal fulfillment snapshot, Tenant &amp; Merchant's membership verification and Identity's token endpoint,
/// behind every HTTP client of the host, routed by host name. The answers have the real contract shape (ORDER_API_CONTRACT.md section 8), which Order's own suite pins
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

    public static readonly Uri TenantMerchantAddress = new("https://tenant-merchant.test/");
    public const string MembershipScope = "svc.tenant-merchant.membership-verification";

    private readonly ConcurrentDictionary<(Guid TenantId, string Subject), string> _members = new();
    private int _membershipCalls;

    /// <summary>Makes <paramref name="subject"/> an active member of the tenant with the role (an open string).</summary>
    public void SetMember(Guid tenantId, string subject, string role) => _members[(tenantId, subject)] = role;

    public void RemoveMember(Guid tenantId, string subject) => _members.TryRemove((tenantId, subject), out _);

    public int MembershipCalls => Volatile.Read(ref _membershipCalls);

    public string? LastMembershipCorrelationId { get; private set; }

    /// <summary>When set, the verification answers this status with no verdict (a down or failing Tenant &amp; Merchant).</summary>
    public HttpStatusCode? MembershipFailure { get; set; }

    /// <summary>When set, the verification answers this raw JSON body with <c>200</c> instead of a verdict (a malformed one).</summary>
    public string? MembershipRawAnswer { get; set; }

    public void HealMembership() => (MembershipFailure, MembershipRawAnswer) = (null, null);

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
            var scope = form.Split('&').Select(pair => pair.Split('=')).Where(pair => pair[0] == "scope").Select(pair => Uri.UnescapeDataString(pair[1])).FirstOrDefault();
            TokenScopes.Enqueue(scope);
            return RefuseTokens is { } refused
                ? new HttpResponseMessage(refused)
                : Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = "stub-token-" + scope, ["token_type"] = "Bearer", ["expires_in"] = 300 });
        }

        if (uri.Host == TenantMerchantAddress.Host)
        {
            return await MembershipAsync(request, uri, cancellationToken);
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

    private async Task<HttpResponseMessage> MembershipAsync(HttpRequestMessage request, Uri uri, CancellationToken cancellationToken)
    {
        const string Prefix = "/internal/v1/tenants/";
        const string Suffix = "/membership-verifications";
        if (request.Method != HttpMethod.Post || !uri.AbsolutePath.StartsWith(Prefix, StringComparison.Ordinal) || !uri.AbsolutePath.EndsWith(Suffix, StringComparison.Ordinal)
            || !Guid.TryParse(uri.AbsolutePath[Prefix.Length..^Suffix.Length], out var tenantId))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        Interlocked.Increment(ref _membershipCalls);
        LastMembershipCorrelationId = request.Headers.TryGetValues("X-Correlation-ID", out var values) ? values.Single() : null;

        // The verification must carry a token issued for its own scope.
        if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: "stub-token-" + MembershipScope })
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        if (MembershipFailure is { } failure)
        {
            return new HttpResponseMessage(failure);
        }

        if (MembershipRawAnswer is { } raw)
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(raw, Encoding.UTF8, "application/json") };
        }

        using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var subject = body.RootElement.GetProperty("subjectId").GetString()!;
        return _members.TryGetValue((tenantId, subject), out var role)
            ? Json(HttpStatusCode.OK, new JsonObject { ["active"] = true, ["role"] = role })
            : Json(HttpStatusCode.OK, new JsonObject { ["active"] = false, ["role"] = null });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage ProblemResponse(HttpStatusCode status, string type) =>
        new(status) { Content = new StringContent(new JsonObject { ["type"] = type, ["title"] = "stub", ["status"] = (int)status }.ToJsonString(), Encoding.UTF8, "application/problem+json") };
}

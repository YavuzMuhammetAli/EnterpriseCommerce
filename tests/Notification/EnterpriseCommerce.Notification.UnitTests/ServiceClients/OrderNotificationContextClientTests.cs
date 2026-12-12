using System.Net;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure.ServiceClients;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.UnitTests.ServiceClients;

/// <summary>Order's notification context client (ADR-043 sections 1 and 4): every answer is classified, and no value is logged.</summary>
public sealed class OrderNotificationContextClientTests : IDisposable
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/order/";
    private const string Subject = "0193c0a0-9999-7000-8000-000000000009";

    private static readonly Guid OrderId = TestData.OrderId;
    private static readonly Guid TenantId = TestData.TenantId;

    private readonly StubInternalApi _api = new();
    private readonly ServiceClientRig _rig;
    private readonly CollectingLogger<OrderNotificationContextClient> _logger = new();

    public OrderNotificationContextClientTests() => _rig = new ServiceClientRig(_api, new Uri("http://order.test/"));

    public void Dispose() => _rig.Dispose();

    private static string Body(string status = "Confirmed") => $$"""
        {"orderId":"{{OrderId:D}}","tenantId":"{{TenantId:D}}","orderNumber":"EC-0000000042","customerSubject":"{{Subject}}","status":"{{status}}","currency":"EUR","total":59.90,"lineCount":2}
        """;

    private OrderNotificationContextClient Client(Uri? baseAddress = null, bool serviceClient = true, HttpClient? http = null)
    {
        var rig = serviceClient ? _rig : new ServiceClientRig(_api, baseAddress ?? _rig.BaseAddress, serviceClientConfigured: false);
        return new OrderNotificationContextClient(
            http ?? rig.Http,
            rig.Tokens,
            Options.Create(new OrderContextOptions { BaseAddress = baseAddress ?? _rig.BaseAddress }),
            rig.ServiceClient,
            _logger);
    }

    [Theory]
    [InlineData("AwaitingPayment")]
    [InlineData("CheckoutFailed")]
    [InlineData("Expired")]
    [InlineData("Confirmed")]
    public async Task AValidContext_IsFound_InAnyStatus_WithTheTokenAndTheCorrelation(string status)
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Body(status)));

        var answer = await Client().GetAsync(OrderId, "corr-42", TestContext.Current.CancellationToken);

        Assert.Equal(ResolutionKind.Found, answer.Kind);
        Assert.Equal(new OrderNotificationContext(OrderId, TenantId, "EC-0000000042", Subject, status, "EUR", 59.90m, 2), answer.Context);
        var request = Assert.Single(_api.ApiRequests);
        Assert.Equal(($"/internal/v1/orders/{OrderId:D}/notification-context", HttpMethod.Get, "token-1", "corr-42"), (request.Path, request.Method, request.Bearer, request.CorrelationId));
        Assert.Contains("scope=svc.order.notification-context", _api.TokenForms.Single(), StringComparison.Ordinal);
        Assert.Contains("client_id=svc-notification", _api.TokenForms.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCorrelationHeader_IsOmitted_WhenThereIsNone()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Body()));

        await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(_api.ApiRequests).CorrelationId);
    }

    [Fact]
    public async Task ATokenIsReused_AcrossCalls()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Body()));
        var client = Client();

        await client.GetAsync(OrderId, null, TestContext.Current.CancellationToken);
        await client.GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Equal(1, _api.TokenRequests);
    }

    [Fact]
    public async Task An404OrderNotFound_IsNotFound()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Problem(HttpStatusCode.NotFound, TypeBase + "order-not-found"));

        var answer = await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Equal(ResolutionKind.NotFound, answer.Kind);
        Assert.Null(answer.Context);
    }

    [Fact]
    public async Task Another404_IsAWrongAddress_NotAnOrder_AndIsUnavailable()
    {
        _api.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Equal(ResolutionKind.Unavailable, (await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken)).Kind);

        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Problem(HttpStatusCode.NotFound, "https://elsewhere.example/other"));

        Assert.Equal(ResolutionKind.Unavailable, (await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken)).Kind);
    }

    [Theory]
    [MemberData(nameof(UnusableStatuses))]
    public async Task EveryOtherStatus_IsUnavailable(HttpStatusCode status)
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Problem(status, TypeBase + "whatever"));

        var answer = await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Equal(ResolutionKind.Unavailable, answer.Kind);
    }

    public static TheoryData<HttpStatusCode> UnusableStatuses() => Transport.UnusableStatusData();

    public static TheoryData<string> BrokenBodies()
    {
        var good = Body();
        var data = new TheoryData<string>();
        foreach (var member in new[] { "orderId", "tenantId", "orderNumber", "customerSubject", "status", "currency", "total", "lineCount" })
        {
            data.Add(Transport.Without(good, member));
        }

        data.Add(Transport.With(good, "orderId", Guid.CreateVersion7().ToString("D")));
        data.Add(Transport.With(good, "orderId", "not-a-guid"));
        data.Add(Transport.With(good, "tenantId", Guid.Empty.ToString("D")));
        data.Add(Transport.With(good, "orderNumber", "EC-42"));
        data.Add(Transport.With(good, "customerSubject", string.Empty));
        data.Add(Transport.With(good, "customerSubject", new string('s', 129)));
        data.Add(Transport.With(good, "customerSubject", 42));
        data.Add(Transport.With(good, "status", "confirmed"));
        data.Add(Transport.With(good, "currency", "EURO"));
        data.Add(Transport.With(good, "total", "59.90"));
        data.Add(Transport.With(good, "total", -1));
        data.Add(Transport.With(good, "total", 59.901m));
        data.Add(Transport.With(good, "lineCount", -1));
        data.Add(Transport.With(good, "lineCount", 1.5));
        data.Add("[]");
        data.Add("\"text\"");
        data.Add("null");
        data.Add("{ not json");
        data.Add(string.Empty);
        return data;
    }

    [Theory]
    [MemberData(nameof(BrokenBodies))]
    public async Task AMalformed200_IsAContractViolation_FoundWithoutAContext_AndNeverLogsTheBody(string body)
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, body));

        var answer = await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Equal(ResolutionKind.Found, answer.Kind);
        Assert.Null(answer.Context);
        Assert.DoesNotContain(_logger.Messages, message => message.Contains(Subject, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOversizedBody_IsAContractViolation_AndIsNeverFullyRead()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Transport.Oversized(OrderContextOptions.MaxResponseBytes)));

        var answer = await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Equal((ResolutionKind.Found, null), (answer.Kind, answer.Context));
    }

    [Fact]
    public async Task A401_RenewsTheTokenOnce_AndTheSecondAnswerCounts()
    {
        var calls = 0;
        _api.Respond = (_, _) => Task.FromResult(++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : StubInternalApi.Json(HttpStatusCode.OK, Body()));

        var answer = await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Equal(ResolutionKind.Found, answer.Kind);
        Assert.Equal(["token-1", "token-2"], _api.ApiRequests.Select(request => request.Bearer));
        Assert.Equal(2, _api.TokenRequests);
    }

    [Fact]
    public async Task ARepeated401_IsUnavailable_AfterOneRenewalOnly()
    {
        _api.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var answer = await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Equal(ResolutionKind.Unavailable, answer.Kind);
        Assert.Equal(2, _api.ApiRequests.Count());
        Assert.Equal(2, _api.TokenRequests);
    }

    [Fact]
    public async Task NoToken_IsUnavailable_AndNothingIsCalled()
    {
        _api.TokenStatus = HttpStatusCode.Unauthorized;

        var answer = await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Equal(ResolutionKind.Unavailable, answer.Kind);
        Assert.Empty(_api.ApiRequests);
    }

    [Fact]
    public async Task AnUnreachableOrder_IsUnavailable()
    {
        _api.Respond = (_, _) => throw new HttpRequestException("connection refused");

        Assert.Equal(ResolutionKind.Unavailable, (await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken)).Kind);
    }

    [Fact]
    public async Task ATimeout_IsUnavailable()
    {
        _api.Respond = async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return StubInternalApi.Json(HttpStatusCode.OK, Body());
        };
        using var http = new HttpClient(_api, disposeHandler: false) { Timeout = TimeSpan.FromMilliseconds(150) };

        var answer = await Client(http: http).GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.Equal(ResolutionKind.Unavailable, answer.Kind);
    }

    [Fact]
    public async Task ACancelledCall_Propagates_NotAnAnswer()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _api.Respond = (_, token) => Task.FromException<HttpResponseMessage>(new OperationCanceledException(token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client().GetAsync(OrderId, null, cancelled.Token));
    }

    [Fact]
    public async Task AnUnconfiguredClient_IsUnavailable_WithoutACall()
    {
        var withoutAddress = new OrderNotificationContextClient(_rig.Http, _rig.Tokens, Options.Create(new OrderContextOptions()), _rig.ServiceClient, _logger);

        Assert.Equal(ResolutionKind.Unavailable, (await withoutAddress.GetAsync(OrderId, null, TestContext.Current.CancellationToken)).Kind);
        Assert.Equal(ResolutionKind.Unavailable, (await Client(serviceClient: false).GetAsync(OrderId, null, TestContext.Current.CancellationToken)).Kind);
        Assert.Empty(_api.Requests);
    }

    [Fact]
    public async Task NothingIsLogged_ThatNamesTheSubject()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Body()));
        await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Transport.With(Body(), "total", "bad")));
        await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);
        _api.Respond = (_, _) => throw new HttpRequestException("refused");
        await Client().GetAsync(OrderId, null, TestContext.Current.CancellationToken);

        Assert.NotEmpty(_logger.Messages);
        Assert.DoesNotContain(_logger.Messages, message => message.Contains(Subject, StringComparison.Ordinal) || message.Contains("token-", StringComparison.Ordinal));
    }
}

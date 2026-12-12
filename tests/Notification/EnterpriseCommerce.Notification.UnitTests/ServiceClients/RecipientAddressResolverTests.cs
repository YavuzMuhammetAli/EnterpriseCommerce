using System.Net;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure.ServiceClients;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.UnitTests.ServiceClients;

/// <summary>
/// Identity's notification address client (ADR-043 sections 2 and 4), tested against a stub: Identity implements the
/// endpoint in M6. No address and no subject is ever logged.
/// </summary>
public sealed class RecipientAddressResolverTests : IDisposable
{
    private const string Email = "ada.lovelace@example.test";
    private const string Subject = "0193c0a0-cccc-7000-8000-00000000000c";

    private readonly StubInternalApi _api = new();
    private readonly ServiceClientRig _rig;
    private readonly CollectingLogger<RecipientAddressResolver> _logger = new();

    public RecipientAddressResolverTests() => _rig = new ServiceClientRig(_api, new Uri("http://identity.test/"));

    public void Dispose() => _rig.Dispose();

    private RecipientAddressResolver Resolver(HttpClient? http = null, bool configured = true) =>
        new(
            http ?? _rig.Http,
            _rig.Tokens,
            Options.Create(new RecipientAddressOptions { BaseAddress = configured ? _rig.BaseAddress : null }),
            _rig.ServiceClient,
            _logger);

    private static string Deliverable(string email = Email) => $$"""{"result":"Deliverable","email":"{{email}}"}""";

    [Fact]
    public async Task ADeliverableAccount_GivesItsAddress_WithTheTokenAndTheCorrelation()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Deliverable()));

        var answer = await Resolver().ResolveAsync(Subject, "corr-9", TestContext.Current.CancellationToken);

        Assert.Equal(AddressKind.Deliverable, answer.Kind);
        Assert.Equal(Email, answer.Email);
        var request = Assert.Single(_api.ApiRequests);
        Assert.Equal(($"/internal/v1/accounts/{Subject}/notification-address", HttpMethod.Get, "token-1", "corr-9"), (request.Path, request.Method, request.Bearer, request.CorrelationId));
        Assert.Contains("scope=svc.identity.notification-recipients", _api.TokenForms.Single(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Unverified", AddressKind.Unverified)]
    [InlineData("Inactive", AddressKind.Inactive)]
    public async Task AnIneligibleAccount_GivesItsVerdict_AndNeverAnAddress(string result, AddressKind expected)
    {
        // Even an address that arrives with a verdict that does not allow one is dropped.
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, $$"""{"result":"{{result}}","email":"{{Email}}"}"""));

        var answer = await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken);

        Assert.Equal(expected, answer.Kind);
        Assert.Null(answer.Email);
    }

    [Fact]
    public async Task An404_IsAnUnknownAccount()
    {
        _api.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Equal(AddressKind.NotFound, (await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken)).Kind);
    }

    [Theory]
    [InlineData("someone")]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("{0193c0a0-cccc-7000-8000-00000000000c}")]
    public async Task ASubjectThatIsNotAnAccountId_IsAnUnknownAccount_WithoutACall(string subject)
    {
        var answer = await Resolver().ResolveAsync(subject, null, TestContext.Current.CancellationToken);

        Assert.Equal(AddressKind.NotFound, answer.Kind);
        Assert.Empty(_api.Requests);
    }

    public static TheoryData<HttpStatusCode> UnusableStatuses() => Transport.UnusableStatusData();

    [Theory]
    [MemberData(nameof(UnusableStatuses))]
    public async Task EveryOtherStatus_IsUnavailable(HttpStatusCode status)
    {
        _api.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(status));

        Assert.Equal(AddressKind.Unavailable, (await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken)).Kind);
    }

    public static TheoryData<string> BrokenBodies() => new()
    {
        """{"result":"Deliverable"}""",
        """{"result":"Deliverable","email":null}""",
        """{"result":"Deliverable","email":""}""",
        """{"result":"Deliverable","email":42}""",
        """{"result":"Deliverable","email":"no-at-sign"}""",
        """{"result":"Deliverable","email":"@example.test"}""",
        """{"result":"Deliverable","email":"ada@"}""",
        """{"result":"Deliverable","email":"a@b@example.test"}""",
        """{"result":"Deliverable","email":"ada lovelace@example.test"}""",
        """{"result":"Deliverable","email":"ada@example.test, eve@example.test"}""",
        """{"result":"Deliverable","email":"Ada <ada@example.test>"}""",
        """{"result":"Deliverable","email":"ada@example.test\r\nBcc: eve@example.test"}""",
        """{"result":"Deliverable","email":"ada@example.test;eve@example.test"}""",
        """{"result":"Maybe","email":"ada@example.test"}""",
        """{"result":null}""",
        """{"result":7}""",
        """{"email":"ada@example.test"}""",
        "[]",
        "\"Deliverable\"",
        "null",
        "{ not json",
        string.Empty,
    };

    [Theory]
    [MemberData(nameof(BrokenBodies))]
    public async Task AMalformed200_IsAContractViolation_DeliverableWithoutAnAddress_AndNothingIsLogged(string body)
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, body));

        var answer = await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken);

        Assert.Equal(AddressKind.Deliverable, answer.Kind);
        Assert.Null(answer.Email);
        Assert.DoesNotContain(_logger.Messages, message => message.Contains("example.test", StringComparison.Ordinal) || message.Contains(Subject, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOversizedBody_IsAContractViolation()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Transport.Oversized(RecipientAddressOptions.MaxResponseBytes)));

        var answer = await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken);

        Assert.Equal((AddressKind.Deliverable, null), (answer.Kind, answer.Email));
    }

    [Fact]
    public async Task A401_RenewsTheTokenOnce()
    {
        var calls = 0;
        _api.Respond = (_, _) => Task.FromResult(++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : StubInternalApi.Json(HttpStatusCode.OK, Deliverable()));

        var answer = await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken);

        Assert.Equal(AddressKind.Deliverable, answer.Kind);
        Assert.Equal(["token-1", "token-2"], _api.ApiRequests.Select(request => request.Bearer));
        Assert.Equal(2, _api.TokenRequests);
    }

    [Fact]
    public async Task ARepeated401_Unreachable_AndATimeout_AreUnavailable()
    {
        _api.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.Equal(AddressKind.Unavailable, (await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken)).Kind);
        Assert.Equal(2, _api.TokenRequests);

        _api.Respond = (_, _) => throw new HttpRequestException("refused");
        Assert.Equal(AddressKind.Unavailable, (await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken)).Kind);

        _api.Respond = async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return StubInternalApi.Json(HttpStatusCode.OK, Deliverable());
        };
        using var http = new HttpClient(_api, disposeHandler: false) { Timeout = TimeSpan.FromMilliseconds(150) };
        Assert.Equal(AddressKind.Unavailable, (await Resolver(http).ResolveAsync(Subject, null, TestContext.Current.CancellationToken)).Kind);
    }

    [Fact]
    public async Task NoToken_IsUnavailable_AndNothingIsCalled()
    {
        _api.TokenStatus = HttpStatusCode.InternalServerError;

        Assert.Equal(AddressKind.Unavailable, (await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken)).Kind);
        Assert.Empty(_api.ApiRequests);
    }

    [Fact]
    public async Task AnUnconfiguredClient_IsUnavailable_WithoutACall()
    {
        Assert.Equal(AddressKind.Unavailable, (await Resolver(configured: false).ResolveAsync(Subject, null, TestContext.Current.CancellationToken)).Kind);
        Assert.Empty(_api.Requests);
    }

    [Fact]
    public async Task NeitherTheAddressNorTheSubject_IsEverLogged()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Deliverable()));
        await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken);
        _api.Respond = (_, _) => throw new HttpRequestException("refused");
        await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken);
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, """{"result":"Deliverable","email":"bad address@example.test"}"""));
        await Resolver().ResolveAsync(Subject, null, TestContext.Current.CancellationToken);

        Assert.NotEmpty(_logger.Messages);
        Assert.DoesNotContain(_logger.Messages, message => message.Contains("example.test", StringComparison.Ordinal) || message.Contains(Subject, StringComparison.Ordinal) || message.Contains("token-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ada@example.test", true)]
    [InlineData("a@b", true)]
    [InlineData("ada.lovelace+tag@sub.example.test", true)]
    [InlineData("", false)]
    [InlineData("ada", false)]
    [InlineData("ada@", false)]
    [InlineData("@x", false)]
    [InlineData("a@b@c", false)]
    [InlineData("a b@c", false)]
    [InlineData("a\tb@c", false)]
    [InlineData("<a@b>", false)]
    [InlineData("a@b,c@d", false)]
    public void TheAddressShape_BoundsWhatReachesTheMessage(string value, bool expected) =>
        Assert.Equal(expected, RecipientAddressResolver.IsAddress(value));

    [Fact]
    public void AnAddressOver254Characters_OrWithALocalPartOver64_IsRefused()
    {
        Assert.False(RecipientAddressResolver.IsAddress(new string('a', 250) + "@b.test"));
        Assert.False(RecipientAddressResolver.IsAddress(new string('a', 65) + "@b.test"));
        Assert.True(RecipientAddressResolver.IsAddress(new string('a', 64) + "@b.test"));
    }
}

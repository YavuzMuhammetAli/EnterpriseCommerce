using System.Net;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure.ServiceClients;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.UnitTests.ServiceClients;

/// <summary>Tenant &amp; Merchant's recipients client (ADR-043 sections 3 and 4): every answer is classified, and no subject is logged.</summary>
public sealed class MerchantRecipientDirectoryTests : IDisposable
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/tenant-merchant/";
    private const string OwnerSubject = "0193c0a0-aaaa-7000-8000-00000000000a";
    private const string AdminSubject = "0193c0a0-bbbb-7000-8000-00000000000b";

    private static readonly Guid TenantId = TestData.TenantId;

    private readonly StubInternalApi _api = new();
    private readonly ServiceClientRig _rig;
    private readonly CollectingLogger<MerchantRecipientDirectory> _logger = new();

    public MerchantRecipientDirectoryTests() => _rig = new ServiceClientRig(_api, new Uri("http://tenant-merchant.test/"));

    public void Dispose() => _rig.Dispose();

    private static string Body(Guid? tenantId = null, string recipients = $$"""[{"subjectId":"{{OwnerSubject}}","role":"MerchantOwner"},{"subjectId":"{{AdminSubject}}","role":"MerchantAdmin"}]""") =>
        $$"""{"tenantId":"{{tenantId ?? TenantId:D}}","recipients":{{recipients}}}""";

    private MerchantRecipientDirectory Directory(HttpClient? http = null, bool configured = true) =>
        new(
            http ?? _rig.Http,
            _rig.Tokens,
            Options.Create(new MerchantRecipientsOptions { BaseAddress = configured ? _rig.BaseAddress : null }),
            _rig.ServiceClient,
            _logger);

    [Fact]
    public async Task TheOwnersAndAdmins_AreFound_WithTheTokenAndTheCorrelation()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Body()));

        var answer = await Directory().GetAsync(TenantId, "corr-7", TestContext.Current.CancellationToken);

        Assert.Equal(DirectoryKind.Found, answer.Kind);
        Assert.Equal(
            [new MerchantRecipient(OwnerSubject, MerchantRecipientRole.Owner), new MerchantRecipient(AdminSubject, MerchantRecipientRole.Admin)],
            answer.Recipients);
        var request = Assert.Single(_api.ApiRequests);
        Assert.Equal(($"/internal/v1/tenants/{TenantId:D}/notification-recipients", HttpMethod.Get, "token-1", "corr-7"), (request.Path, request.Method, request.Bearer, request.CorrelationId));
        Assert.Contains("scope=svc.tenant-merchant.notification-recipients", _api.TokenForms.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoRecipients_IsFound_WithAnEmptyList()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Body(recipients: "[]")));

        var answer = await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken);

        Assert.Equal(DirectoryKind.Found, answer.Kind);
        Assert.Empty(answer.Recipients);
    }

    [Fact]
    public async Task An404TenantNotFound_IsTenantInactive()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Problem(HttpStatusCode.NotFound, TypeBase + "tenant-not-found"));

        Assert.Equal(DirectoryKind.TenantInactive, (await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken)).Kind);
    }

    [Fact]
    public async Task Another404_IsAWrongAddress_NotATenant_AndIsUnavailable()
    {
        _api.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Equal(DirectoryKind.Unavailable, (await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken)).Kind);

        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Problem(HttpStatusCode.NotFound, TypeBase + "membership-not-found"));
        Assert.Equal(DirectoryKind.Unavailable, (await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken)).Kind);
    }

    public static TheoryData<HttpStatusCode> UnusableStatuses() => Transport.UnusableStatusData();

    [Theory]
    [MemberData(nameof(UnusableStatuses))]
    public async Task EveryOtherStatus_IsUnavailable(HttpStatusCode status)
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Problem(status, TypeBase + "whatever"));

        Assert.Equal(DirectoryKind.Unavailable, (await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken)).Kind);
    }

    public static TheoryData<string> BrokenBodies() => new()
    {
        Body(tenantId: Guid.CreateVersion7()),
        """{"recipients":[]}""",
        $$"""{"tenantId":"{{TenantId:D}}"}""",
        $$$"""{"tenantId":"{{{TenantId:D}}}","recipients":{}}""",
        $$"""{"tenantId":"not-a-guid","recipients":[]}""",
        Body(recipients: $$"""[{"subjectId":"{{OwnerSubject}}","role":"MerchantStaff"}]"""),
        Body(recipients: $$"""[{"subjectId":"{{OwnerSubject}}","role":"Owner"}]"""),
        Body(recipients: $$"""[{"subjectId":"{{OwnerSubject}}"}]"""),
        Body(recipients: """[{"role":"MerchantOwner"}]"""),
        Body(recipients: """[{"subjectId":"","role":"MerchantOwner"}]"""),
        Body(recipients: """[{"subjectId":42,"role":"MerchantOwner"}]"""),
        Body(recipients: $$"""[{"subjectId":"{{new string('s', 129)}}","role":"MerchantOwner"}]"""),
        Body(recipients: $$"""[{"subjectId":"{{OwnerSubject}}","role":"MerchantOwner"},"text"]"""),
        Body(recipients: $$"""[{"subjectId":"{{OwnerSubject}}","role":"MerchantOwner"},{"subjectId":"bad\u0001subject","role":"MerchantAdmin"}]"""),
        "[]",
        "null",
        "{ not json",
        string.Empty,
    };

    [Theory]
    [MemberData(nameof(BrokenBodies))]
    public async Task AMalformed200_IsAContractViolation_NeverAPartialList(string body)
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, body));

        var answer = await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken);

        // The marker the delivery processor refuses: Found with one recipient that has no subject.
        Assert.Equal(DirectoryKind.Found, answer.Kind);
        Assert.Equal([string.Empty], answer.Recipients.Select(recipient => recipient.SubjectId));
        Assert.DoesNotContain(_logger.Messages, message => message.Contains(OwnerSubject, StringComparison.Ordinal) || message.Contains(AdminSubject, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOversizedBody_IsAContractViolation()
    {
        _api.Respond = (_, _) => Task.FromResult(StubInternalApi.Json(HttpStatusCode.OK, Transport.Oversized(MerchantRecipientsOptions.MaxResponseBytes)));

        var answer = await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken);

        Assert.Equal([string.Empty], answer.Recipients.Select(recipient => recipient.SubjectId));
    }

    [Fact]
    public async Task A401_RenewsTheTokenOnce()
    {
        var calls = 0;
        _api.Respond = (_, _) => Task.FromResult(++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : StubInternalApi.Json(HttpStatusCode.OK, Body()));

        var answer = await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken);

        Assert.Equal(DirectoryKind.Found, answer.Kind);
        Assert.Equal(["token-1", "token-2"], _api.ApiRequests.Select(request => request.Bearer));
    }

    [Fact]
    public async Task ARepeated401_NoToken_Unreachable_AndATimeout_AreUnavailable()
    {
        _api.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        Assert.Equal(DirectoryKind.Unavailable, (await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken)).Kind);
        Assert.Equal(2, _api.TokenRequests);

        _api.Respond = (_, _) => throw new HttpRequestException("refused");
        Assert.Equal(DirectoryKind.Unavailable, (await Directory().GetAsync(TenantId, null, TestContext.Current.CancellationToken)).Kind);

        _api.Respond = async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return StubInternalApi.Json(HttpStatusCode.OK, Body());
        };
        using var http = new HttpClient(_api, disposeHandler: false) { Timeout = TimeSpan.FromMilliseconds(150) };
        Assert.Equal(DirectoryKind.Unavailable, (await Directory(http).GetAsync(TenantId, null, TestContext.Current.CancellationToken)).Kind);

        _api.TokenStatus = HttpStatusCode.InternalServerError;
        using var fresh = new ServiceClientRig(_api, new Uri("http://tenant-merchant.test/"));
        var noToken = new MerchantRecipientDirectory(fresh.Http, fresh.Tokens, Options.Create(new MerchantRecipientsOptions { BaseAddress = fresh.BaseAddress }), fresh.ServiceClient, _logger);
        Assert.Equal(DirectoryKind.Unavailable, (await noToken.GetAsync(TenantId, null, TestContext.Current.CancellationToken)).Kind);
    }

    [Fact]
    public async Task AnUnconfiguredClient_IsUnavailable_WithoutACall()
    {
        Assert.Equal(DirectoryKind.Unavailable, (await Directory(configured: false).GetAsync(TenantId, null, TestContext.Current.CancellationToken)).Kind);
        Assert.Empty(_api.Requests);
    }
}

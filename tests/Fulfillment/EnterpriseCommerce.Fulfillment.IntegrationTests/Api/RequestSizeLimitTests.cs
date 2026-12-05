using System.Net;
using System.Net.Http.Headers;
using System.Text;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Api;

/// <summary>
/// The 64 KiB request body limit, on real Kestrel: the in-memory test server does not enforce body size limits. As in
/// Cart and Catalog, the 413 contract is tested with bodies whose only fault is their size: a declared oversized body, and
/// a chunked body that is valid JSON up to the limit (leading white space). Nothing is written.
/// </summary>
public sealed class RequestSizeLimitTests : IAsyncLifetime
{
    private const int Limit = 64 * 1024;

    private readonly FulfillmentApiFixture _fixture = new();
    private WebApplicationFactory<Program>? _factory;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _factory = _fixture.CreateFactory();
        _factory.UseKestrel(0);
        _factory.StartServer();
    }

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task AnOversizedBody_Answers413_AndNothingIsVerifiedOrWritten()
    {
        _fixture.RequireAvailable();
        var tenant = _fixture.NewTenant(out var owner, out _, out _);
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _fixture.MerchantToken(owner));
        var path = $"/api/v1/fulfillment/tenants/{tenant}/fulfillments/{Guid.NewGuid()}/shipment";
        var calls = _fixture.Order.MembershipCalls;

        using var declared = new ByteArrayContent(new byte[Limit + 1]);
        declared.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var declaredRequest = new HttpRequestMessage(HttpMethod.Put, path) { Content = declared };
        declaredRequest.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        using var declaredResponse = await client.SendAsync(declaredRequest, TestContext.Current.CancellationToken);

        var json = new string(' ', Limit) + "{\"carrierName\":\"Example Post\"}";
        using var chunked = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        chunked.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var chunkedRequest = new HttpRequestMessage(HttpMethod.Put, path) { Content = chunked };
        chunkedRequest.Headers.TransferEncodingChunked = true;
        chunkedRequest.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        using var chunkedResponse = await client.SendAsync(chunkedRequest, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declaredResponse.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunkedResponse.StatusCode);
        Assert.Equal(calls, _fixture.Order.MembershipCalls);
    }
}

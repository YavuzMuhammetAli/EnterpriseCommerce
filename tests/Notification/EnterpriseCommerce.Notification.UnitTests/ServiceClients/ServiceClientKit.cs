using System.Net;
using System.Security.Cryptography;
using System.Text;
using EnterpriseCommerce.Notification.Infrastructure.ServiceClients;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Notification.UnitTests.ServiceClients;

/// <summary>
/// One in-process stand-in for Identity's token endpoint and the internal API under test. A request to the token endpoint is
/// answered with a numbered token (<c>token-1</c>, <c>token-2</c>, ...); every other request goes to <see cref="Respond" />.
/// Every request is recorded, with the bearer token and the correlation header it carried.
/// </summary>
internal sealed class StubInternalApi : HttpMessageHandler
{
    public static readonly Uri TokenEndpoint = new("http://identity.test/connect/token");

    private int _tokens;

    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
        (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

    /// <summary>The status of the token endpoint; anything but 200 gives no token.</summary>
    public HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;

    public List<RecordedRequest> Requests { get; } = [];

    public List<string> TokenForms { get; } = [];

    public int TokenRequests => _tokens;

    public IEnumerable<RecordedRequest> ApiRequests => Requests.Where(request => request.Path != TokenEndpoint.AbsolutePath);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add(new RecordedRequest(
            request.Method,
            path,
            request.Headers.Authorization?.Parameter,
            request.Headers.TryGetValues("X-Correlation-ID", out var values) ? values.Single() : null));

        if (request.RequestUri == TokenEndpoint)
        {
            TokenForms.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (TokenStatus != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(TokenStatus);
            }

            var number = Interlocked.Increment(ref _tokens);
            return Json(HttpStatusCode.OK, $$"""{"access_token":"token-{{number}}","token_type":"Bearer","expires_in":300}""");
        }

        return await Respond(request, cancellationToken);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Problem(HttpStatusCode status, string type) =>
        new(status) { Content = new StringContent($$"""{"type":"{{type}}","status":{{(int)status}}}""", Encoding.UTF8, "application/problem+json") };
}

internal sealed record RecordedRequest(HttpMethod Method, string Path, string? Bearer, string? CorrelationId);

/// <summary>An <see cref="IHttpClientFactory" /> whose every client uses one handler, which it never disposes.</summary>
internal sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary>Builds the pieces a client needs around a <see cref="StubInternalApi" />, with a throwaway RSA key.</summary>
internal sealed class ServiceClientRig : IDisposable
{
    private readonly string _keyPath = Path.Combine(Path.GetTempPath(), $"ec-notification-unit-{Guid.NewGuid():N}.pem");

    public ServiceClientRig(StubInternalApi api, Uri? baseAddress, TimeSpan? callTimeout = null, bool serviceClientConfigured = true)
    {
        Api = api;
        using (var rsa = RSA.Create(2048))
        {
            File.WriteAllText(_keyPath, rsa.ExportPkcs8PrivateKeyPem());
        }

        ServiceClient = Options.Create(serviceClientConfigured
            ? new ServiceClientOptions { TokenEndpoint = StubInternalApi.TokenEndpoint, Issuer = new Uri("http://identity.test/"), PrivateKeyPath = _keyPath }
            : new ServiceClientOptions());
        Tokens = new NotificationServiceTokenProvider(new SingleHandlerFactory(api), ServiceClient, TimeProvider.System);
        Http = new HttpClient(api, disposeHandler: false) { Timeout = callTimeout ?? TimeSpan.FromSeconds(5) };
        BaseAddress = baseAddress;
    }

    public StubInternalApi Api { get; }

    public IOptions<ServiceClientOptions> ServiceClient { get; }

    public NotificationServiceTokenProvider Tokens { get; }

    public HttpClient Http { get; }

    public Uri? BaseAddress { get; }

    public CollectingLogger<T> Logger<T>() => new();

    public void Dispose()
    {
        Tokens.Dispose();
        Http.Dispose();
        File.Delete(_keyPath);
    }
}

/// <summary>A logger that keeps everything it is asked to write, so a test can prove that a value never reached a log.</summary>
internal sealed class CollectingLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Messages.Add($"{logLevel} {formatter(state, exception)} {exception}");
}

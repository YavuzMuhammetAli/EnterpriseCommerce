using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace EnterpriseCommerce.Order.Infrastructure.ServiceClients;

/// <summary>Why a call gave no HTTP answer at all: a bounded set, safe to log and to use as a failure category.</summary>
internal enum CallFailure
{
    None,
    NotConfigured,
    NoToken,
    Timeout,
    Unreachable,
}

/// <summary>
/// One call's answer: its status and parsed JSON body (a resource or a problem), or why there is none. A body that is
/// not JSON leaves <see cref="Body"/> <c>null</c>; the caller decides whether that is malformed.
/// </summary>
internal sealed record ServiceResponse(CallFailure Failure, int Status, JsonDocument? Body) : IDisposable
{
    /// <summary>The RFC 9457 problem type of a problem answer, or <c>null</c>.</summary>
    public string? ProblemType =>
        Body?.RootElement is { ValueKind: JsonValueKind.Object } root
        && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;

    public void Dispose() => Body?.Dispose();
}

/// <summary>
/// One authenticated call to another service's internal API with an <c>svc-order</c> service token (ADR-031 section 9):
/// the token is renewed and the call repeated once after a <c>401</c>, and <c>X-Correlation-ID</c> and any extra
/// headers (the <c>Idempotency-Key</c>) are sent. W3C trace context flows through <see cref="HttpClient"/>.
/// </summary>
/// <remarks>
/// It never throws for a remote failure, and it never logs: the caller classifies the answer and logs without the body
/// or the token. The caller's own cancellation stays a cancellation; an <see cref="HttpClient"/> timeout is
/// <see cref="CallFailure.Timeout"/>.
/// </remarks>
internal static class ServiceHttpCaller
{
    private const string CorrelationHeader = "X-Correlation-ID";

    public static async Task<ServiceResponse> SendAsync(
        HttpClient httpClient,
        OrderServiceTokenProvider tokens,
        string scope,
        Uri? baseAddress,
        bool serviceClientSpecified,
        HttpMethod method,
        string relativePath,
        object? body,
        IReadOnlyDictionary<string, string>? headers,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        if (baseAddress is null || !serviceClientSpecified)
        {
            return new ServiceResponse(CallFailure.NotConfigured, 0, null);
        }

        for (var attempt = 1; ; attempt++)
        {
            string accessToken;
            try
            {
                accessToken = await tokens.GetAsync(scope, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new ServiceResponse(CallFailure.NoToken, 0, null);
            }

            using var request = new HttpRequestMessage(method, new Uri(baseAddress, relativePath))
            {
                Content = body is null ? null : JsonContent.Create(body),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.ParseAdd("application/json");
            if (correlationId is { Length: > 0 })
            {
                request.Headers.TryAddWithoutValidation(CorrelationHeader, correlationId);
            }

            foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            HttpResponseMessage response;
            try
            {
                response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or TimeoutException or IOException)
            {
                return new ServiceResponse(exception is TaskCanceledException or TimeoutException ? CallFailure.Timeout : CallFailure.Unreachable, 0, null);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
                {
                    // The cached service token may have been revoked or expired early.
                    tokens.Invalidate(scope);
                    continue;
                }

                JsonDocument? json = null;
                try
                {
                    var text = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (text.Length > 0)
                    {
                        json = JsonDocument.Parse(text);
                    }
                }
                catch (JsonException)
                {
                    json = null;
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
                {
                    return new ServiceResponse(CallFailure.Timeout, 0, null);
                }

                return new ServiceResponse(CallFailure.None, (int)response.StatusCode, json);
            }
        }
    }
}

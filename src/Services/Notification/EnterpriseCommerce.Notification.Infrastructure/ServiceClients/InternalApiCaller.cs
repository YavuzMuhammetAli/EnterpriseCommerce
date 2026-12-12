using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace EnterpriseCommerce.Notification.Infrastructure.ServiceClients;

/// <summary>Why an internal call gave no usable answer: a bounded set, safe to log.</summary>
internal enum InternalCallFailure
{
    None,
    NotConfigured,
    NoToken,
    NotReached,
    UnexpectedStatus,

    /// <summary>A <c>200</c> whose body is not JSON, or is larger than the endpoint's bound: a contract violation.</summary>
    MalformedBody,
}

/// <summary>
/// The outcome of an internal call: the parsed <c>200</c> body, or why there is none. For a non-<c>200</c> status the
/// problem's <c>type</c> is kept, so that a caller recognizes a documented problem and not just any <c>404</c>.
/// </summary>
internal sealed record InternalCallResult(JsonDocument? Body, InternalCallFailure Failure, int? StatusCode, string? ProblemType, Exception? Exception) : IDisposable
{
    public void Dispose() => Body?.Dispose();
}

/// <summary>
/// One authenticated <c>GET</c> to another service's internal API with a <c>svc-notification</c> service token (ADR-043
/// section 4): the token is renewed and the call retried once after a <c>401</c>, and the <c>X-Correlation-ID</c> is
/// propagated. The body is read at most <c>maxResponseBytes</c>: a larger one is a contract violation, never buffered. It
/// never throws for a remote failure: the caller maps every failure to its own answer. It never logs; the caller logs
/// without the body or the token.
/// </summary>
internal static class InternalApiCaller
{
    private const string CorrelationHeader = "X-Correlation-ID";

    public static async Task<InternalCallResult> GetAsync(
        HttpClient httpClient,
        NotificationServiceTokenProvider tokens,
        string scope,
        Uri? baseAddress,
        bool serviceClientSpecified,
        string relativePath,
        int maxResponseBytes,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        if (baseAddress is null || !serviceClientSpecified)
        {
            return new InternalCallResult(null, InternalCallFailure.NotConfigured, null, null, null);
        }

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            string accessToken;
            try
            {
                accessToken = await tokens.GetAsync(scope, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new InternalCallResult(null, InternalCallFailure.NoToken, null, null, exception);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseAddress, relativePath));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (correlationId is { Length: > 0 })
            {
                request.Headers.TryAddWithoutValidation(CorrelationHeader, correlationId);
            }

            HttpResponseMessage response;
            try
            {
                response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (Exception exception) when (exception is HttpRequestException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return new InternalCallResult(null, InternalCallFailure.NotReached, null, null, exception);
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
                    var bytes = await ReadBoundedAsync(response, maxResponseBytes, cancellationToken);
                    if (bytes is null)
                    {
                        return new InternalCallResult(null, InternalCallFailure.MalformedBody, (int)response.StatusCode, null, null);
                    }

                    json = JsonDocument.Parse(bytes);
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        // The caller owns and disposes the body of a 200.
                        var answer = json;
                        json = null;
                        return new InternalCallResult(answer, InternalCallFailure.None, 200, null, null);
                    }

                    var type = json.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("type", out var problemType) && problemType.ValueKind == JsonValueKind.String
                        ? problemType.GetString()
                        : null;
                    return new InternalCallResult(null, InternalCallFailure.UnexpectedStatus, (int)response.StatusCode, type, null);
                }
                catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException)
                {
                    // An unreadable body: a non-200 keeps its status, a 200 is unusable.
                    var failure = response.StatusCode == HttpStatusCode.OK ? InternalCallFailure.MalformedBody : InternalCallFailure.UnexpectedStatus;
                    return new InternalCallResult(null, failure, (int)response.StatusCode, null, exception);
                }
                catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // The call's own timeout elapsed while the body was read.
                    return new InternalCallResult(null, InternalCallFailure.NotReached, null, null, exception);
                }
                finally
                {
                    json?.Dispose();
                }
            }
        }

        return new InternalCallResult(null, InternalCallFailure.UnexpectedStatus, (int)HttpStatusCode.Unauthorized, null, null);
    }

    /// <summary>The body, or <c>null</c> when it is larger than <paramref name="maxBytes" />; never more than that is held.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}

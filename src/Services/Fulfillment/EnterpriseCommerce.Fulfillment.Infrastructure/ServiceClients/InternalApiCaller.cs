using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace EnterpriseCommerce.Fulfillment.Infrastructure.ServiceClients;

/// <summary>Why an internal call gave no usable answer: a bounded set, safe to log.</summary>
internal enum InternalCallFailure
{
    None,
    NotConfigured,
    NoToken,
    NotReached,
    UnexpectedStatus,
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
/// One authenticated <c>GET</c> to another service's internal API with a <c>svc-fulfillment</c> service token (ADR-038
/// section 3): the token is renewed and the call retried once after a <c>401</c>, and the <c>X-Correlation-ID</c> is
/// propagated. It never throws for a remote failure: the caller maps every failure to its own answer. It never logs; the
/// caller logs without the body or the token. A copy of Inventory's caller, for <c>GET</c> and with the problem type.
/// </summary>
internal static class InternalApiCaller
{
    private const string CorrelationHeader = "X-Correlation-ID";

    public static async Task<InternalCallResult> GetAsync(
        HttpClient httpClient,
        FulfillmentServiceTokenProvider tokens,
        string scope,
        Uri? baseAddress,
        bool serviceClientSpecified,
        string relativePath,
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
                response = await httpClient.SendAsync(request, cancellationToken);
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
                    json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        // The caller owns and disposes the body of a 200.
                        var body = json;
                        json = null;
                        return new InternalCallResult(body, InternalCallFailure.None, 200, null, null);
                    }

                    var type = json.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("type", out var problemType) && problemType.ValueKind == JsonValueKind.String
                        ? problemType.GetString()
                        : null;
                    return new InternalCallResult(null, InternalCallFailure.UnexpectedStatus, (int)response.StatusCode, type, null);
                }
                catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException)
                {
                    // An unreadable body: a non-200 keeps its status, a 200 is unusable.
                    return new InternalCallResult(null, InternalCallFailure.UnexpectedStatus, (int)response.StatusCode, null, exception);
                }
                finally
                {
                    json?.Dispose();
                }
            }
        }

        return new InternalCallResult(null, InternalCallFailure.UnexpectedStatus, (int)HttpStatusCode.Unauthorized, null, null);
    }
}

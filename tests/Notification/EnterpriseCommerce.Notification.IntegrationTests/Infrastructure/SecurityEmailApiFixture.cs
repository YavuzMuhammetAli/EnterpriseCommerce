using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using EnterpriseCommerce.Notification.Application.Delivery;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

/// <summary>Counts the wake-ups of the delivery worker (the intake must signal a new notification and nothing else).</summary>
public sealed class CountingWakeSignal : IDeliveryWakeSignal
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Wake() => Interlocked.Increment(ref _count);
}

/// <summary>
/// The real Notification host with the security-email intake configured: <c>svc-identity</c> on the allow-list and one allowed
/// link origin. The delivery worker is off, so an accepted notification stays <c>Pending</c> and the tests see exactly what
/// the endpoint wrote.
/// </summary>
public sealed class SecurityEmailApiFixture : NotificationApiFixture
{
    public const string Scope = "svc.notification.security-email";
    public const string Client = "svc-identity";
    public const string Origin = "https://accounts.example.test";

    private WebApplicationFactory<Program>? _api;

    public CountingWakeSignal Wake { get; } = new();

    public WebApplicationFactory<Program> Api => _api ??= CreateFactory(configure: Configure);

    public static void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Notification:SecurityEmails:AllowedClientIds:0", Client);
        builder.UseSetting("Notification:SecurityEmails:AllowedLinkOrigins:0", Origin);
        builder.UseSetting("Notification:Delivery:Enabled", "false");
    }

    public override async ValueTask DisposeAsync()
    {
        if (_api is not null)
        {
            await _api.DisposeAsync();
        }

        await base.DisposeAsync();
    }

    /// <summary>A host like <see cref="Api"/> with the counting wake signal, for the tests that watch it.</summary>
    public WebApplicationFactory<Program> CreateObservedFactory() =>
        CreateFactory(configure: builder =>
        {
            Configure(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<IDeliveryWakeSignal>(Wake));
        });

    /// <summary>A service token of <paramref name="client"/> with the given audience and scope.</summary>
    public string ServiceToken(string client = Client, string audience = TestTokenIssuer.ServiceAudience, string? scope = Scope, string principalType = "service") =>
        Tokens.CreateToken(new TokenSpec
        {
            Subject = client,
            ClientId = client,
            PrincipalType = principalType,
            Audiences = [audience],
            Scope = scope,
        });

    /// <summary>A valid body of a delivery. <paramref name="token"/> is the secret part of the link.</summary>
    public static Dictionary<string, object?> Body(Guid deliveryId, string recipient, string token, string purpose = "EmailConfirmation") => new()
    {
        ["deliveryId"] = deliveryId,
        ["purpose"] = purpose,
        ["recipient"] = recipient,
        ["link"] = $"{Origin}{(purpose == "PasswordReset" ? "/account/reset-password" : "/account/confirm-email")}?token={token}",
    };

    public static async Task<HttpResponseMessage> PostAsync(
        HttpClient client,
        string? bearer,
        object body,
        string? idempotencyKey,
        string? rawJson = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/v1/security-emails")
        {
            Content = new StringContent(rawJson ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public async Task<int> RowCountAsync(Guid deliveryId) =>
        await Database.ScalarAsync<int>("SELECT COUNT(*) FROM Notifications WHERE IdempotencyKey = @k", ("@k", $"security:{Client}:{deliveryId:D}"));

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.Clone();

    public static void AssertNoStore(HttpResponseMessage response) =>
        Assert.True(response.Headers.CacheControl?.NoStore == true, $"Expected Cache-Control: no-store on {(int)response.StatusCode}.");

    public static bool IsRefusal(HttpStatusCode status) => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
}

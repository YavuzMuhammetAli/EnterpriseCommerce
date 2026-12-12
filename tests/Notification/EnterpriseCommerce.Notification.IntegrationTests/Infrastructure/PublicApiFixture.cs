using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;

/// <summary>
/// The real Notification host for the public API (history and preferences), with the delivery worker off so that the rows the
/// tests seed stay as they are. <see cref="Limited"/> is a second host with a five-request window per subject.
/// </summary>
public sealed class PublicApiFixture : NotificationApiFixture
{
    public const int LimitedPermits = 5;

    private WebApplicationFactory<Program>? _api;
    private WebApplicationFactory<Program>? _limited;

    public WebApplicationFactory<Program> Api => _api ??= CreateFactory(configure: Configure);

    public WebApplicationFactory<Program> Limited => _limited ??= CreateFactory(configure: builder =>
    {
        Configure(builder);
        builder.UseSetting("Notification:RateLimiting:PermitLimit", LimitedPermits.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Notification:RateLimiting:WindowSeconds", "60");
    });

    public static void Configure(IWebHostBuilder builder) => builder.UseSetting("Notification:Delivery:Enabled", "false");

    public override async ValueTask DisposeAsync()
    {
        if (_api is not null)
        {
            await _api.DisposeAsync();
        }

        if (_limited is not null)
        {
            await _limited.DisposeAsync();
        }

        await base.DisposeAsync();
    }

    /// <summary>A subject no other test uses.</summary>
    public static string NewSubject() => $"subject-{Guid.NewGuid():N}";

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string url,
        string? bearer,
        string? json = null,
        string? ifMatch = null,
        string? correlationId = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (correlationId is not null)
        {
            request.Headers.Add("X-Correlation-ID", correlationId);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public static Task<HttpResponseMessage> GetAsync(HttpClient client, string url, string? bearer, string? correlationId = null) =>
        SendAsync(client, HttpMethod.Get, url, bearer, correlationId: correlationId);

    public static Task<HttpResponseMessage> PutAsync(HttpClient client, string category, string? bearer, string json, string? ifMatch, string? correlationId = null) =>
        SendAsync(client, HttpMethod.Put, $"/api/v1/notifications/preferences/{category}", bearer, json, ifMatch, correlationId);

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.Clone();

    public static void AssertNoStore(HttpResponseMessage response) =>
        Assert.True(response.Headers.CacheControl?.NoStore == true, $"Expected Cache-Control: no-store on {(int)response.StatusCode}.");

    /// <summary>A customer notification of <paramref name="subject"/>, created at <paramref name="createdAt"/> (a database-relative time).</summary>
    public async Task<NotificationAggregate> SeedAsync(string subject, DateTimeOffset createdAt)
    {
        var notification = Seed.Customer(createdAt);
        notification.Claim("w", createdAt.AddMinutes(1), createdAt, Seed.Policy, Seed.NoJitter);
        notification.AssignRecipientSubject("w", subject);
        await Seed.InsertAsync(Database, notification);
        return notification;
    }

    public static string ETagOf(HttpResponseMessage response) =>
        response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("The answer has no ETag.");
}

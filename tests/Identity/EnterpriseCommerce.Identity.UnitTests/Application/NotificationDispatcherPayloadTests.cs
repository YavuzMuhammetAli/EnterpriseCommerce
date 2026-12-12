using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EnterpriseCommerce.Identity.Application.SecurityEmails;
using EnterpriseCommerce.Identity.Domain.Security;
using EnterpriseCommerce.Identity.Domain.SecurityEmails;
using EnterpriseCommerce.Identity.Infrastructure.SecurityEmails;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EnterpriseCommerce.Identity.UnitTests.Application;

/// <summary>The handover body Identity sends to Notification (IDENTITY_API_CONTRACT.md section 4a), with the optional token expiry.</summary>
public sealed class NotificationDispatcherPayloadTests : IDisposable
{
    private readonly string _keyPath = Path.Combine(Path.GetTempPath(), $"ec-unit-{Guid.NewGuid():N}.pem");

    public NotificationDispatcherPayloadTests()
    {
        using var rsa = RSA.Create(2048);
        File.WriteAllText(_keyPath, rsa.ExportPkcs8PrivateKeyPem());
    }

    public void Dispose()
    {
        File.Delete(_keyPath);
        GC.SuppressFinalize(this);
    }

    private (NotificationSecurityEmailDispatcher Dispatcher, Recorder Handler) Create()
    {
        var options = Options.Create(new NotificationDeliveryOptions
        {
            BaseAddress = new Uri("https://notification.test/"),
            TokenEndpoint = new Uri("https://identity.test/connect/token"),
            Issuer = new Uri("https://identity.test/"),
            PrivateKeyPath = _keyPath,
        });
        var handler = new Recorder();
        var tokens = new NotificationServiceTokenProvider(new Factory(handler), options, TimeProvider.System);
        return (new NotificationSecurityEmailDispatcher(new HttpClient(handler), tokens, options, NullLogger<NotificationSecurityEmailDispatcher>.Instance), handler);
    }

    [Fact]
    public async Task TheBody_CarriesTheDeliveryPurposeRecipientLinkAndTheTokensExpiry_AndTheKeyIsTheDeliveryId()
    {
        var (dispatcher, handler) = Create();
        var deliveryId = Guid.CreateVersion7();
        var expiresAt = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.FromHours(3));
        var message = new SecurityEmailMessage(
            deliveryId, SecurityTokenPurpose.PasswordReset, "ada@example.test", new Uri("https://id.test/account/reset-password?token=abc"), expiresAt);

        var outcome = await dispatcher.DispatchAsync(message, CancellationToken.None);

        Assert.Equal(SecurityEmailDispatchOutcome.Delivered, outcome);
        var body = JsonDocument.Parse(handler.HandoverBody!).RootElement;
        Assert.Equal(deliveryId, body.GetProperty("deliveryId").GetGuid());
        Assert.Equal("PasswordReset", body.GetProperty("purpose").GetString());
        Assert.Equal("ada@example.test", body.GetProperty("recipient").GetString());
        Assert.Equal("https://id.test/account/reset-password?token=abc", body.GetProperty("link").GetString());
        Assert.Equal(expiresAt.ToUniversalTime(), body.GetProperty("expiresAtUtc").GetDateTimeOffset());
        Assert.Equal(deliveryId.ToString(), handler.IdempotencyKey);
    }

    [Fact]
    public async Task WithoutAnExpiry_TheMemberIsNull_SoNotificationAppliesItsOwnCaps()
    {
        var (dispatcher, handler) = Create();
        var message = new SecurityEmailMessage(Guid.CreateVersion7(), SecurityTokenPurpose.EmailConfirmation, "ada@example.test", new Uri("https://id.test/account/confirm-email?token=abc"));

        await dispatcher.DispatchAsync(message, CancellationToken.None);

        var body = JsonDocument.Parse(handler.HandoverBody!).RootElement;
        Assert.Equal(JsonValueKind.Null, body.GetProperty("expiresAtUtc").ValueKind);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public string? HandoverBody { get; private set; }

        public string? IdempotencyKey { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/connect/token")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"t","expires_in":300}""", Encoding.UTF8, "application/json"),
                };
            }

            HandoverBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            IdempotencyKey = request.Headers.GetValues("Idempotency-Key").Single();
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}

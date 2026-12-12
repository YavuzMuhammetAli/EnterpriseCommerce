using System.Net.Http.Json;
using System.Text.Json;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Email;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnterpriseCommerce.Notification.IntegrationTests.Email;

/// <summary>
/// The adapter against a real SMTP server, Mailpit (the Compose <c>mailsink</c> profile), through the development sink settings.
/// Opt-in: set <c>EC_TEST_MAILPIT</c> to the SMTP address (for example <c>127.0.0.1:1025</c>, or <c>mailpit:1025</c> inside the
/// Compose network); the HTTP API is read from the same host on port 8025, or from <c>EC_TEST_MAILPIT_API</c>. Without the
/// variable the tests are skipped <b>even where infrastructure tests are required</b>: Mailpit is a development tool and CI does not run it.
/// </summary>
public sealed class MailpitTests
{
    public const string SmtpVariable = "EC_TEST_MAILPIT";

    public const string ApiVariable = "EC_TEST_MAILPIT_API";

    private static (string Host, int Port, Uri Api) Require()
    {
        var smtp = Environment.GetEnvironmentVariable(SmtpVariable);
        if (string.IsNullOrWhiteSpace(smtp))
        {
            Assert.Skip($"Mailpit test: set {SmtpVariable} (for example 127.0.0.1:1025) with the Compose mailsink profile running.");
        }

        var separator = smtp.LastIndexOf(':');
        var host = smtp[..separator];
        var port = int.Parse(smtp[(separator + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        var api = Environment.GetEnvironmentVariable(ApiVariable);
        return (host, port, new Uri(string.IsNullOrWhiteSpace(api) ? $"http://{host}:8025/" : $"http://{api}/"));
    }

    [Fact]
    public async Task AMessage_SentThroughTheDevelopmentSink_ArrivesInMailpit_WithItsMessageIdAndBothParts()
    {
        var (host, port, api) = Require();

        // The settings go through the real validation: the sink is refused for a non-local host.
        var options = new EmailOptions
        {
            Provider = "DevelopmentSink",
            Host = host,
            Port = port,
            Security = "None",
            FromAddress = "notifications@example.test",
            FromName = "EnterpriseCommerce",
        };
        var (settings, errors) = options.Evaluate(isDevelopment: true);
        Assert.Empty(errors);
        var sender = new SmtpEmailSender(settings!, TimeProvider.System, NullLogger<SmtpEmailSender>.Instance);
        var id = Guid.CreateVersion7();
        var recipient = $"ec-{id:N}@example.test";
        var message = new EmailMessage(id, recipient, "Mailpit check ü", "Plain text şğı", "<p>Html şğı</p>");

        var result = await sender.SendAsync(message, TestContext.Current.CancellationToken);

        Assert.Equal(AttemptOutcome.Accepted, result.Outcome);
        using var http = new HttpClient { BaseAddress = api, Timeout = TimeSpan.FromSeconds(10) };
        var summary = await FindAsync(http, recipient);
        try
        {
            using var detail = JsonDocument.Parse(await http.GetStringAsync($"api/v1/message/{summary.GetProperty("ID").GetString()}", TestContext.Current.CancellationToken));
            var root = detail.RootElement;
            Assert.Contains($"{id:D}@example.test", root.GetProperty("MessageID").GetString(), StringComparison.Ordinal);
            Assert.Equal("Mailpit check ü", root.GetProperty("Subject").GetString());
            Assert.Equal("notifications@example.test", root.GetProperty("From").GetProperty("Address").GetString());
            Assert.Contains("Plain text şğı", root.GetProperty("Text").GetString(), StringComparison.Ordinal);
            Assert.Contains("<p>Html şğı</p>", root.GetProperty("HTML").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            using var delete = new HttpRequestMessage(HttpMethod.Delete, "api/v1/messages") { Content = JsonContent.Create(new { IDs = new[] { summary.GetProperty("ID").GetString() } }) };
            using var response = await http.SendAsync(delete, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ASinkThatIsNotThere_IsTransient()
    {
        _ = Require();
        var closed = new EmailSettings(EmailProviderKind.DevelopmentSink, "127.0.0.1", 1, SmtpSecurity.None, null, null, "notifications@example.test", null, "example.test", TimeSpan.FromSeconds(5));

        var result = await new SmtpEmailSender(closed, TimeProvider.System, NullLogger<SmtpEmailSender>.Instance)
            .SendAsync(new EmailMessage(Guid.CreateVersion7(), "ada@example.test", "s", "t", "<p>h</p>"), TestContext.Current.CancellationToken);

        Assert.Equal(AttemptOutcome.Transient, result.Outcome);
    }

    private static async Task<JsonElement> FindAsync(HttpClient http, string recipient)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var body = await http.GetStringAsync($"api/v1/search?query={Uri.EscapeDataString($"to:{recipient}")}", TestContext.Current.CancellationToken);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0)
            {
                return messages[0].Clone();
            }

            Assert.True(DateTime.UtcNow < deadline, "The message did not reach Mailpit.");
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }
}

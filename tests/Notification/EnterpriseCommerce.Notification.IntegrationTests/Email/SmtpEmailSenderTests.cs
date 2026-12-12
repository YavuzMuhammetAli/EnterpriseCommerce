using System.Text;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Infrastructure.Email;
using EnterpriseCommerce.Notification.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace EnterpriseCommerce.Notification.IntegrationTests.Email;

/// <summary>
/// The SMTP adapter against a <b>scripted fake SMTP server</b> (<see cref="FakeSmtpServer" />): a loopback listener that speaks
/// just enough SMTP and answers from a script. These tests prove the adapter's message, its conversation and its
/// classification of the replies and failures ADR-041 section 4 names. They do <b>not</b> prove integration with a real
/// provider: real servers differ in their wording, extensions, enhanced status codes and timing. The opt-in Mailpit test
/// (<see cref="MailpitTests" />) sends to a real SMTP server, and a real provider is a production gate.
/// </summary>
public sealed class SmtpEmailSenderTests
{
    private const string Recipient = "ada@example.test";

    private const string Subject = "Your order EC-0000000042 is confirmed ü";

    private const string TextBody = "Text body: Siparişiniz onaylandı. ş ğ ı";

    private const string HtmlBody = "<!DOCTYPE html><html lang=\"tr\"><body><p>Html body: Siparişiniz onaylandı. ş ğ ı</p></body></html>";

    private static EmailSettings Settings(
        int port,
        SmtpSecurity security = SmtpSecurity.None,
        TimeSpan? timeout = null,
        string? username = null,
        string? secret = null) =>
        new(
            username is null ? EmailProviderKind.DevelopmentSink : EmailProviderKind.Smtp,
            "127.0.0.1",
            port,
            security,
            username,
            secret,
            "notifications@example.test",
            "EnterpriseCommerce",
            "example.test",
            timeout ?? TimeSpan.FromSeconds(10));

    private static EmailMessage Message(Guid? id = null, string recipient = Recipient) =>
        new(id ?? Guid.CreateVersion7(), recipient, Subject, TextBody, HtmlBody);

    private static SmtpEmailSender Sender(EmailSettings settings, ILogger<SmtpEmailSender>? logger = null) =>
        new(settings, TimeProvider.System, logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SmtpEmailSender>.Instance);

    private static Task<EmailSendResult> SendAsync(FakeSmtpServer server, EmailMessage? message = null, TimeSpan? timeout = null) =>
        Sender(Settings(server.Port, timeout: timeout)).SendAsync(message ?? Message(), TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnAcceptedMessage_IsReportedAccepted_WithTheProvidersQueueId_AndTheRightConversation()
    {
        await using var server = FakeSmtpServer.Start();
        var id = Guid.CreateVersion7();

        var result = await SendAsync(server, message: Message(id));

        Assert.Equal((AttemptOutcome.Accepted, null, "ABC123"), (result.Outcome, result.ErrorCode, result.ProviderMessageId));
        Assert.True(result.Duration > TimeSpan.Zero);
        Assert.Equal(["EHLO", "MAIL", "RCPT", "DATA", "QUIT"], server.Commands.ToArray());
        Assert.Equal(1, server.Connections);

        var mime = await ParseAsync(server.Messages.Single());
        Assert.Equal($"{id:D}@example.test", mime.MessageId);
        Assert.Equal(("notifications@example.test", "EnterpriseCommerce"), (((MailboxAddress)mime.From.Single()).Address, ((MailboxAddress)mime.From.Single()).Name));
        Assert.Equal(Recipient, ((MailboxAddress)mime.To.Single()).Address);
        Assert.Equal(Subject, mime.Subject);
        Assert.InRange(mime.Date, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal("auto-generated", mime.Headers["Auto-Submitted"]);

        var alternative = Assert.IsType<MultipartAlternative>(mime.Body);
        Assert.Collection(
            alternative,
            part => Assert.Equal(("text", "plain", TextBody), (part.ContentType.MediaType, part.ContentType.MediaSubtype, ((TextPart)part).Text.TrimEnd())),
            part => Assert.Equal(("text", "html", HtmlBody), (part.ContentType.MediaType, part.ContentType.MediaSubtype, ((TextPart)part).Text.TrimEnd())));
        Assert.Equal("utf-8", ((TextPart)alternative[0]).ContentType.Charset?.ToLowerInvariant());

        // No tracking and no receipt requests.
        Assert.DoesNotContain(mime.Headers, header => header.Field.StartsWith("X-", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(mime.Headers, header => header.Field is "Disposition-Notification-To" or "Return-Receipt-To" or "List-Unsubscribe");

        var raw = Encoding.UTF8.GetString(server.Messages.Single());
        Assert.Contains($"Message-Id: <{id:D}@example.test>", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ARetry_SendsTheSameMessageId()
    {
        await using var server = FakeSmtpServer.Start();
        var message = Message();

        await SendAsync(server, message: message);
        await SendAsync(server, message: message);

        var ids = await Task.WhenAll(server.Messages.Select(async raw => (await ParseAsync(raw)).MessageId));
        Assert.Equal(2, ids.Length);
        Assert.Single(ids.Distinct());
    }

    [Fact]
    public async Task ASuccessfulAuthentication_ThenSend_IsAccepted()
    {
        await using var server = FakeSmtpServer.Start(script => script.AdvertiseAuth = true);

        var result = await Sender(Settings(server.Port, username: "notifier", secret: "not-a-real-secret")).SendAsync(Message(), TestContext.Current.CancellationToken);

        Assert.Equal(AttemptOutcome.Accepted, result.Outcome);
        Assert.Contains("AUTH", server.Commands);
    }

    // ---- Transient ----

    [Theory]
    [InlineData("Greeting", "421 4.3.2 Service not available", "smtp-421")]
    [InlineData("MailReply", "450 4.2.1 Mailbox busy", "smtp-450")]
    [InlineData("RcptReply", "450 4.2.1 Mailbox busy", "smtp-450")]
    [InlineData("RcptReply", "451 4.3.0 Local error", "smtp-451")]
    [InlineData("DataReply", "451 4.3.0 Local error", "smtp-451")]
    [InlineData("EndOfDataReply", "452 4.2.2 Insufficient storage", "smtp-452")]
    [InlineData("MailReply", "421 4.3.2 Shutting down", "smtp-421")]
    public async Task AFourHundredReply_BeforeTheEndOfData_IsTransient(string step, string reply, string code)
    {
        await using var server = FakeSmtpServer.Start(script => Apply(script, step, reply));

        var result = await SendAsync(server);

        Assert.Equal((AttemptOutcome.Transient, code), (result.Outcome, result.ErrorCode));
        Assert.Null(result.ProviderMessageId);
    }

    [Fact]
    public async Task AnUnreachableServer_IsTransient()
    {
        var server = FakeSmtpServer.Start();
        var port = server.Port;
        await server.DisposeAsync();

        var result = await Sender(Settings(port, timeout: TimeSpan.FromSeconds(5))).SendAsync(Message(), TestContext.Current.CancellationToken);

        Assert.Equal((AttemptOutcome.Transient, "connection-failed"), (result.Outcome, result.ErrorCode));
    }

    [Fact]
    public async Task AGarbledGreeting_IsTransient()
    {
        await using var server = FakeSmtpServer.Start(script => script.Greeting = "this is not smtp");

        var result = await SendAsync(server);

        Assert.Equal((AttemptOutcome.Transient, "connection-failed"), (result.Outcome, result.ErrorCode));
    }

    [Fact]
    public async Task AConnectionDroppedBeforeData_IsTransient()
    {
        await using var server = FakeSmtpServer.Start(script => script.DropOnCommand = "RCPT");

        var result = await SendAsync(server);

        Assert.Equal((AttemptOutcome.Transient, "connection-failed"), (result.Outcome, result.ErrorCode));
        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task ASlowServer_BeforeData_TimesOut_AsTransient_WithinTheTimeout()
    {
        await using var server = FakeSmtpServer.Start(script => script.DelayBeforeMailReply = TimeSpan.FromSeconds(20));
        var started = DateTime.UtcNow;

        var result = await SendAsync(server, timeout: TimeSpan.FromSeconds(1));

        Assert.Equal((AttemptOutcome.Transient, "timeout"), (result.Outcome, result.ErrorCode));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10), "The send must end near its timeout.");
        Assert.Empty(server.Messages);
    }

    // ---- Permanent ----

    [Theory]
    [InlineData("RcptReply", "550 5.1.1 No such mailbox", "smtp-550")]
    [InlineData("RcptReply", "551 5.1.6 User moved", "smtp-551")]
    [InlineData("RcptReply", "553 5.1.3 Bad mailbox syntax", "smtp-553")]
    [InlineData("RcptReply", "554 5.2.1 Mailbox disabled", "smtp-554")]
    [InlineData("EndOfDataReply", "554 5.6.0 Message rejected", "smtp-554")]
    [InlineData("DataReply", "554 5.3.0 No data accepted", "smtp-554")]
    [InlineData("RcptReply", "599 Unknown permanent failure", "smtp-599")]
    public async Task AFiveHundredReply_AboutTheRecipientOrTheMessage_IsPermanent(string step, string reply, string code)
    {
        await using var server = FakeSmtpServer.Start(script => Apply(script, step, reply));

        var result = await SendAsync(server);

        Assert.Equal((AttemptOutcome.Permanent, code), (result.Outcome, result.ErrorCode));
    }

    [Theory]
    [InlineData("not an address")]
    [InlineData("a@b@c")]
    [InlineData("ada@example.test\r\nBcc: evil@example.test")]
    public async Task AnInvalidRecipient_IsPermanent_AndNothingIsSent(string recipient)
    {
        await using var server = FakeSmtpServer.Start();

        var result = await Sender(Settings(server.Port)).SendAsync(Message(recipient: recipient), TestContext.Current.CancellationToken);

        Assert.Equal((AttemptOutcome.Permanent, "recipient-invalid"), (result.Outcome, result.ErrorCode));
        Assert.Equal(0, server.Connections);
    }

    // ---- ConfigurationError ----

    [Theory]
    [InlineData("RcptReply", "550 5.7.1 Relay access denied", "smtp-550")]
    [InlineData("MailReply", "550 5.7.1 Sender not allowed", "smtp-550")]
    [InlineData("MailReply", "553 5.1.8 Sender address rejected", "smtp-553")]
    [InlineData("MailReply", "530 5.7.0 Authentication required", "smtp-auth-required")]
    [InlineData("EndOfDataReply", "554 5.7.1 Rejected by policy", "smtp-554")]
    public async Task ASenderRelayOrPolicyError_IsAConfigurationError(string step, string reply, string code)
    {
        await using var server = FakeSmtpServer.Start(script => Apply(script, step, reply));

        var result = await SendAsync(server);

        Assert.Equal((AttemptOutcome.ConfigurationError, code), (result.Outcome, result.ErrorCode));
    }

    [Fact]
    public async Task AnAuthenticationFailure_IsAConfigurationError()
    {
        await using var server = FakeSmtpServer.Start(script =>
        {
            script.AdvertiseAuth = true;
            script.AuthReply = "535 5.7.8 Authentication credentials invalid";
        });

        var result = await Sender(Settings(server.Port, username: "notifier", secret: "wrong")).SendAsync(Message(), TestContext.Current.CancellationToken);

        Assert.Equal((AttemptOutcome.ConfigurationError, "smtp-auth-failed"), (result.Outcome, result.ErrorCode));
        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task StartTls_ThatTheServerDoesNotOffer_IsAConfigurationError_AndNothingIsSentInTheClear()
    {
        await using var server = FakeSmtpServer.Start();

        var result = await Sender(Settings(server.Port, security: SmtpSecurity.StartTls)).SendAsync(Message(), TestContext.Current.CancellationToken);

        Assert.Equal((AttemptOutcome.ConfigurationError, "smtp-capability-missing"), (result.Outcome, result.ErrorCode));
        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task ACertificateNobodyTrusts_IsAConfigurationError()
    {
        await using var server = FakeSmtpServer.Start(script => script.ImplicitTlsWithSelfSignedCertificate = true);

        var result = await Sender(Settings(server.Port, security: SmtpSecurity.SslOnConnect)).SendAsync(Message(), TestContext.Current.CancellationToken);

        Assert.Equal((AttemptOutcome.ConfigurationError, "tls-failure"), (result.Outcome, result.ErrorCode));
        Assert.Empty(server.Messages);
    }

    // ---- Ambiguous ----

    [Fact]
    public async Task AConnectionDroppedAfterData_IsAmbiguous()
    {
        await using var server = FakeSmtpServer.Start(script => script.AfterData = AfterData.Drop);

        var result = await SendAsync(server);

        Assert.Equal((AttemptOutcome.Ambiguous, "disconnected-after-data"), (result.Outcome, result.ErrorCode));
        Assert.Single(server.Messages);
    }

    [Fact]
    public async Task ATimeoutAfterData_IsAmbiguous_AtTheTimeout()
    {
        await using var server = FakeSmtpServer.Start(script => script.AfterData = AfterData.Hang);
        var started = DateTime.UtcNow;

        var result = await SendAsync(server, timeout: TimeSpan.FromSeconds(1));

        Assert.Equal((AttemptOutcome.Ambiguous, "timeout-after-data"), (result.Outcome, result.ErrorCode));
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(10));
        Assert.Single(server.Messages);
    }

    [Fact]
    public async Task A421_AfterData_IsAmbiguous()
    {
        await using var closing = FakeSmtpServer.Start(script => script.EndOfDataReply = "421 4.3.2 Service closing channel");

        var result = await SendAsync(closing);

        Assert.Equal((AttemptOutcome.Ambiguous, "smtp-421-after-data"), (result.Outcome, result.ErrorCode));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServerAdvertisingChunking_StillReceivesData_NotBdat(bool pipelining)
    {
        await using var server = FakeSmtpServer.Start(script =>
        {
            script.AdvertiseChunking = true;
            script.AdvertisePipelining = pipelining;
        });

        var result = await SendAsync(server);

        Assert.Equal((AttemptOutcome.Accepted, "EHLO MAIL RCPT DATA QUIT"), (result.Outcome, string.Join(' ', server.Commands) + string.Join(';', server.Faults)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADropAfterTheContent_WithChunkingAdvertised_IsStillAmbiguous(bool pipelining)
    {
        await using var server = FakeSmtpServer.Start(script =>
        {
            script.AdvertiseChunking = true;
            script.AdvertisePipelining = pipelining;
            script.AfterData = AfterData.Drop;
        });

        var result = await SendAsync(server);

        Assert.Equal((AttemptOutcome.Ambiguous, "disconnected-after-data"), (result.Outcome, result.ErrorCode));
        Assert.DoesNotContain("BDAT", server.Commands);
    }

    [Fact]
    public void TheObserver_TreatsABdatCommandAsTheContentHavingStarted_AndKeepsNothing()
    {
        var observer = new SmtpConversationObserver();
        var mail = Encoding.ASCII.GetBytes("MAIL FROM:<a@b>\r\nBD");
        observer.LogClient(mail, 0, mail.Length);
        Assert.False(observer.DataAccepted);

        var rest = Encoding.ASCII.GetBytes("AT 100 LAST\r\n");
        observer.LogClient(rest, 0, rest.Length);
        Assert.True(observer.DataAccepted);
    }

    // ---- Cancellation ----

    [Fact]
    public async Task CancellationByTheHost_IsNotAResult_WhateverTheConversationWasDoing()
    {
        await using var server = FakeSmtpServer.Start(script => script.AfterData = AfterData.Hang);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sender(Settings(server.Port, timeout: TimeSpan.FromSeconds(30))).SendAsync(Message(), cancellation.Token));
    }

    [Fact]
    public async Task ACancelledTokenBeforeTheSend_ThrowsWithoutConnecting()
    {
        await using var server = FakeSmtpServer.Start();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sender(Settings(server.Port)).SendAsync(Message(), cancellation.Token));

        Assert.Equal(0, server.Connections);
    }

    // ---- Logging ----

    [Fact]
    public async Task TheLog_NamesTheNotificationAndTheCode_NeverTheAddressSubjectOrBody()
    {
        await using var server = FakeSmtpServer.Start(script => script.RcptReply = "550 5.1.1 No such mailbox ada@example.test");
        var logger = new CapturingLogger();
        var id = Guid.CreateVersion7();

        var result = await Sender(Settings(server.Port), logger).SendAsync(Message(id), TestContext.Current.CancellationToken);

        Assert.Equal(AttemptOutcome.Permanent, result.Outcome);
        var logged = Assert.Single(logger.Messages);
        Assert.Contains(id.ToString("D"), logged, StringComparison.Ordinal);
        Assert.Contains("smtp-550", logged, StringComparison.Ordinal);
        Assert.Contains("5.1.1", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("ada@", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("example.test", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("order", logged, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Siparişiniz", logged, StringComparison.Ordinal);
        Assert.DoesNotContain("mailbox", logged, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ada@example.test", result.ErrorCode, StringComparison.Ordinal);
    }

    [Fact]
    public void TheEmailMessage_NeverPrintsItsContent()
    {
        var text = Message().ToString();

        Assert.DoesNotContain("ada@", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Siparişiniz", text, StringComparison.Ordinal);
    }

    private static void Apply(SmtpScript script, string step, string reply)
    {
        switch (step)
        {
            case "Greeting": script.Greeting = reply; break;
            case "MailReply": script.MailReply = reply; break;
            case "RcptReply": script.RcptReply = reply; break;
            case "DataReply": script.DataReply = reply; break;
            case "EndOfDataReply": script.EndOfDataReply = reply; break;
            default: throw new ArgumentOutOfRangeException(nameof(step));
        }
    }

    private static async Task<MimeMessage> ParseAsync(byte[] raw)
    {
        using var stream = new MemoryStream(raw);
        return await MimeMessage.LoadAsync(stream, TestContext.Current.CancellationToken);
    }

    private sealed class CapturingLogger : ILogger<SmtpEmailSender>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            Assert.Null(exception);
        }
    }
}

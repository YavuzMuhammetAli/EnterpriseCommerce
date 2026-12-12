using System.Diagnostics;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using EnterpriseCommerce.Notification.Application.Delivery;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using SystemAuthenticationException = System.Security.Authentication.AuthenticationException;

namespace EnterpriseCommerce.Notification.Infrastructure.Email;

/// <summary>
/// The email provider adapter (ADR-041): one SMTP connection per send, a <c>multipart/alternative</c> message, and the
/// classification of every failure into the five outcomes of the port.
/// </summary>
/// <remarks>
/// <para>
/// <b>One connection per send.</b> A pooled connection would need keep-alive handling, a reset between messages and a decision
/// about a connection that failed mid-conversation. The delivery rate of a transactional service does not justify that, and a
/// fresh connection makes "where did it fail" exact.
/// </para>
/// <para>
/// <b>Where the SMTP conversation was when it failed.</b> MailKit does not say which command a socket failure interrupted, so
/// the adapter watches the conversation with a protocol observer (<see cref="SmtpConversationObserver" />): the server's
/// <c>354</c> reply is the one point after which the message content is on its way. A timeout, a disconnect or an I/O failure
/// after it is <b>ambiguous</b> (the server may have accepted the message); before it, nothing was sent, so it is transient.
/// A command <b>rejection</b> is different: it is a definite answer (MailKit's <see cref="SmtpCommandException" /> carries the
/// reply code and the command it answered), so it never is ambiguous, except a <c>421</c> after the content (the server is
/// closing, and the end-of-data answer is lost).
/// </para>
/// <para>
/// Nothing the adapter logs or returns contains an address, a subject or a body: only the notification ID, the outcome, the
/// reply code and the enhanced status code.
/// </para>
/// </remarks>
internal sealed partial class SmtpEmailSender(EmailSettings settings, TimeProvider time, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    /// <summary>The longest provider message ID the adapter returns.</summary>
    internal const int MaxProviderMessageIdLength = 64;

    [GeneratedRegex(@"\b([45]\.\d{1,3}\.\d{1,3})\b")]
    private static partial Regex EnhancedStatusPattern();

    [GeneratedRegex(@"(?:queued as|\bid[= ])\s*([A-Za-z0-9._\-]{4,64})", RegexOptions.IgnoreCase)]
    private static partial Regex ProviderIdPattern();

    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();

        var stopwatch = Stopwatch.StartNew();
        if (!TryBuild(message, out var mime))
        {
            return Finish(message, EmailSendResult.Permanent("recipient-invalid", stopwatch.Elapsed), null);
        }

        var observer = new SmtpConversationObserver();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.Timeout);
        using var client = new SmtpClient(observer)
        {
            Timeout = (int)settings.Timeout.TotalMilliseconds,
            LocalDomain = settings.FromDomain,
        };

        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, ToSecureSocketOptions(settings.Security), timeout.Token);
            if (settings.Username is not null)
            {
                await client.AuthenticateAsync(settings.Username, settings.Secret ?? string.Empty, timeout.Token);
            }

            // MailKit 5.x: SmtpClient.Capabilities is read-only, but SmtpCapabilities.Disable(SmtpCapability) lets a caller
            // clear what the server advertised, and SendAsync then uses the classic DATA path. With CHUNKING the content goes out in BDAT commands and
            // the server never sends the 354 the observer waits for, so a failure after the content would read as transient.
            // Cleared after connect and authenticate, because both refresh the capabilities (STARTTLS and AUTH re-issue EHLO).
            client.Capabilities.Disable(SmtpCapability.Chunking);
            client.Capabilities.Disable(SmtpCapability.BinaryMime);
            var response = await client.SendAsync(mime, timeout.Token);
            var accepted = EmailSendResult.Accepted(stopwatch.Elapsed, ExtractProviderId(response.ResponseText));
            await QuitQuietlyAsync(client, cancellationToken);
            return Finish(message, accepted, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping. Not a result: the attempt stays in flight and the next lease holder reads it as ambiguous.
            throw;
        }
        catch (Exception exception)
        {
            var timedOut = exception is OperationCanceledException || IsTimeout(exception);
            var (result, enhanced) = Classify(exception, timedOut, observer.DataAccepted, stopwatch.Elapsed);
            return Finish(message, result, enhanced);
        }
    }

    /// <summary>
    /// The classification of ADR-041 section 4. <paramref name="dataAccepted" /> is whether the server's <c>354</c> was seen: the
    /// message content was then on its way.
    /// </summary>
    internal static (EmailSendResult Result, string? EnhancedStatus) Classify(Exception exception, bool timedOut, bool dataAccepted, TimeSpan duration)
    {
        switch (exception)
        {
            case SmtpCommandException command:
                return ClassifyCommand(command, dataAccepted, duration);

            case MailKit.Security.AuthenticationException:
                return (EmailSendResult.ConfigurationError("smtp-auth-failed", duration), null);

            case ServiceNotAuthenticatedException:
                return (EmailSendResult.ConfigurationError("smtp-auth-required", duration), null);

            case SslHandshakeException:
            case SystemAuthenticationException:
                return (EmailSendResult.ConfigurationError("tls-failure", duration), null);

            case NotSupportedException when !dataAccepted:
                // MailKit: the server does not offer STARTTLS (or an authentication mechanism) that the settings require.
                return (EmailSendResult.ConfigurationError("smtp-capability-missing", duration), null);

            default:
                // A timeout, a closed or reset connection, an unreadable reply, a failed connect or name resolution.
                if (dataAccepted)
                {
                    return (EmailSendResult.Ambiguous(timedOut ? "timeout-after-data" : "disconnected-after-data", duration), null);
                }

                return (EmailSendResult.Transient(timedOut ? "timeout" : exception is SocketException or IOException or SmtpProtocolException ? "connection-failed" : "unclassified", duration), null);
        }
    }

    private static (EmailSendResult Result, string? EnhancedStatus) ClassifyCommand(SmtpCommandException exception, bool dataAccepted, TimeSpan duration)
    {
        var code = (int)exception.StatusCode;
        var enhanced = EnhancedStatusPattern().Match(exception.Message ?? string.Empty) is { Success: true } match ? match.Groups[1].Value : null;
        var label = $"smtp-{code}";

        if (code is >= 400 and < 500)
        {
            // A 421 means the server is closing. After the content it may or may not have taken the message.
            return (code == 421 && dataAccepted ? EmailSendResult.Ambiguous("smtp-421-after-data", duration) : EmailSendResult.Transient(label, duration), enhanced);
        }

        if (code is >= 500 and < 600)
        {
            var isSetupError = code is 530 or 534 or 535 or 538
                || exception.ErrorCode == SmtpErrorCode.SenderNotAccepted
                || enhanced?.StartsWith("5.7.", StringComparison.Ordinal) == true;
            return (isSetupError ? EmailSendResult.ConfigurationError(label, duration) : EmailSendResult.Permanent(label, duration), enhanced);
        }

        return (EmailSendResult.Transient("unclassified", duration), enhanced);
    }

    private static bool IsTimeout(Exception exception) =>
        exception is TimeoutException
        || (exception is IOException { InnerException: TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut } })
        || (exception is SocketException { SocketErrorCode: SocketError.TimedOut });

    private bool TryBuild(EmailMessage message, out MimeMessage mime)
    {
        mime = new MimeMessage();
        if (message.Recipient.Any(char.IsControl) || !MailboxAddress.TryParse(message.Recipient, out var recipient))
        {
            return false;
        }

        mime.From.Add(new MailboxAddress(settings.FromName, settings.FromAddress));
        mime.To.Add(recipient);
        mime.Subject = message.Subject;
        mime.Date = time.GetUtcNow();

        // Deterministic: a retry after an ambiguous outcome sends the same Message-ID (ADR-041 section 5).
        mime.MessageId = $"{message.MessageIdLocalPart}@{settings.FromDomain}";

        // Marks the message as machine-generated so that automatic responders do not answer it. No tracking header or pixel.
        mime.Headers.Add("Auto-Submitted", "auto-generated");

        var alternative = new MultipartAlternative
        {
            new TextPart("plain") { Text = message.TextBody, ContentTransferEncoding = ContentEncoding.QuotedPrintable },
            new TextPart("html") { Text = message.HtmlBody, ContentTransferEncoding = ContentEncoding.QuotedPrintable },
        };
        mime.Body = alternative;
        return true;
    }

    private static SecureSocketOptions ToSecureSocketOptions(SmtpSecurity security) => security switch
    {
        SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
        SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
        _ => SecureSocketOptions.None,
    };

    private static string? ExtractProviderId(string? response)
    {
        if (string.IsNullOrWhiteSpace(response) || ProviderIdPattern().Match(response) is not { Success: true } match)
        {
            return null;
        }

        var id = match.Groups[1].Value;
        return id.Length <= MaxProviderMessageIdLength ? id : id[..MaxProviderMessageIdLength];
    }

    /// <summary>QUIT after an accepted message. Its failure changes nothing: the message was accepted.</summary>
    private static async Task QuitQuietlyAsync(SmtpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(TimeSpan.FromSeconds(5));
            await client.DisconnectAsync(quit: true, bound.Token);
        }
        catch (Exception)
        {
            // Accepted is accepted.
        }
    }

    private EmailSendResult Finish(EmailMessage message, EmailSendResult result, string? enhancedStatus)
    {
        if (result.Outcome != Domain.Notifications.AttemptOutcome.Accepted)
        {
            LogNotAccepted(logger, message.NotificationId, result.Outcome.ToString(), result.ErrorCode, enhancedStatus);
        }

        return result;
    }

    [LoggerMessage(EventId = 10200, Level = LogLevel.Warning, Message = "The email provider did not accept notification {NotificationId}: {Outcome} ({ErrorCode}, enhanced status {EnhancedStatus})")]
    private static partial void LogNotAccepted(ILogger logger, Guid notificationId, string outcome, string? errorCode, string? enhancedStatus);
}

/// <summary>
/// Watches the server's replies for the <c>354</c> that answers <c>DATA</c> (MailKit's protocol logger hook). It keeps no
/// content: it looks at the first three bytes of every server line and forgets the rest, and it ignores the client's bytes. It
/// is the only way to learn, from outside MailKit, that the message content has started to leave.
/// </summary>
internal sealed class SmtpConversationObserver : IProtocolLogger
{
    private readonly byte[] _lineStart = new byte[3];

    private int _lineStartLength;

    private readonly byte[] _clientLineStart = new byte[4];

    private int _clientLineLength;

    private bool _clientAtLineStart = true;

    private bool _atLineStart = true;

    /// <summary>Whether the server answered <c>DATA</c> with <c>354</c>: the content was then sent.</summary>
    public bool DataAccepted { get; private set; }

    public IAuthenticationSecretDetector? AuthenticationSecretDetector { get; set; }

    public void LogConnect(Uri uri)
    {
    }

    /// <summary>
    /// Defence in depth: if the client ever sends <c>BDAT</c> (CHUNKING), the content is on its way as well. Only the first
    /// four bytes of each client line are looked at, and nothing is kept.
    /// </summary>
    public void LogClient(byte[] buffer, int offset, int count)
    {
        for (var i = offset; i < offset + count; i++)
        {
            var value = buffer[i];
            if (_clientAtLineStart)
            {
                _clientAtLineStart = false;
                _clientLineLength = 0;
            }

            if (_clientLineLength < _clientLineStart.Length)
            {
                _clientLineStart[_clientLineLength++] = value;
                if (_clientLineLength == _clientLineStart.Length && _clientLineStart.AsSpan().SequenceEqual("BDAT"u8))
                {
                    DataAccepted = true;
                }
            }

            if (value == (byte)'\n')
            {
                _clientAtLineStart = true;
            }
        }
    }

    public void LogServer(byte[] buffer, int offset, int count)
    {
        for (var i = offset; i < offset + count; i++)
        {
            var value = buffer[i];
            if (_atLineStart)
            {
                _atLineStart = false;
                _lineStartLength = 0;
            }

            if (_lineStartLength < _lineStart.Length)
            {
                _lineStart[_lineStartLength++] = value;
                if (_lineStartLength == _lineStart.Length && _lineStart[0] == (byte)'3' && _lineStart[1] == (byte)'5' && _lineStart[2] == (byte)'4')
                {
                    DataAccepted = true;
                }
            }

            if (value == (byte)'\n')
            {
                _atLineStart = true;
            }
        }
    }

    public void Dispose()
    {
    }
}

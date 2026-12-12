using EnterpriseCommerce.Notification.Domain.Notifications;

namespace EnterpriseCommerce.Notification.Application.Delivery;

/// <summary>
/// A prepared message. It carries the recipient and the body, so it never prints them: a log of it shows only its ID.
/// </summary>
/// <param name="NotificationId">The notification. It makes the Message-ID, so a retry carries the same one (ADR-040 section 6).</param>
/// <param name="Recipient">The address. Never logged.</param>
public sealed record EmailMessage(Guid NotificationId, string Recipient, string Subject, string TextBody, string HtmlBody)
{
    /// <summary>
    /// The local part of the Message-ID, <c>{notificationId}</c>. The adapter completes it to <c>&lt;{notificationId}@{senderDomain}&gt;</c>
    /// (ADR-041 section 5): the sender domain is its configuration.
    /// </summary>
    public string MessageIdLocalPart => NotificationId.ToString("D");

    public override string ToString() => $"EmailMessage {NotificationId}";
}

/// <summary>The answer of the provider port: exactly one of five outcomes (ADR-041 section 1).</summary>
/// <param name="Outcome">Never <see cref="AttemptOutcome.InFlight" />.</param>
/// <param name="ErrorCode">A bounded, lower-case code such as <c>smtp-550</c>. Never a provider text.</param>
/// <param name="ProviderMessageId">Only with <see cref="AttemptOutcome.Accepted" />, when the provider gives one.</param>
/// <param name="Duration">How long the send took.</param>
public sealed record EmailSendResult(AttemptOutcome Outcome, string? ErrorCode, string? ProviderMessageId, TimeSpan Duration)
{
    public static EmailSendResult Accepted(TimeSpan duration, string? providerMessageId = null) =>
        new(AttemptOutcome.Accepted, null, providerMessageId, duration);

    public static EmailSendResult Transient(string code, TimeSpan duration) => new(AttemptOutcome.Transient, code, null, duration);

    public static EmailSendResult Permanent(string code, TimeSpan duration) => new(AttemptOutcome.Permanent, code, null, duration);

    public static EmailSendResult ConfigurationError(string code, TimeSpan duration) => new(AttemptOutcome.ConfigurationError, code, null, duration);

    public static EmailSendResult Ambiguous(string code, TimeSpan duration) => new(AttemptOutcome.Ambiguous, code, null, duration);

    /// <summary>The domain's record of the attempt.</summary>
    public AttemptResult ToAttemptResult() =>
        new(Outcome, ErrorCode, ProviderMessageId, (int)Math.Min(int.MaxValue, Math.Max(0, Duration.TotalMilliseconds)));
}

/// <summary>
/// The email provider (ADR-041). It carries no provider type. An adapter returns an outcome for every failure it understands and
/// never throws for one: cancellation is the only exception it lets through.
/// </summary>
public interface IEmailSender
{
    Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary>A rendered email: what <see cref="ITemplateRenderer" /> produces. It may hold a link, so it never prints itself.</summary>
public sealed record RenderedEmail(string Subject, string TextBody, string HtmlBody, int TemplateVersion, string Culture)
{
    public override string ToString() => $"RenderedEmail v{TemplateVersion} {Culture}";
}

/// <summary>A template could not be rendered: it is unknown, in this version or culture, or a placeholder has no value. A defect, never user input.</summary>
public sealed class TemplateRenderException : Exception
{
    public TemplateRenderException()
    {
    }

    public TemplateRenderException(string message)
        : base(message)
    {
    }

    public TemplateRenderException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Renders a template in memory (ADR-040 section 9). Links are inserted only into security emails, already validated.</summary>
public interface ITemplateRenderer
{
    /// <exception cref="TemplateRenderException">The template cannot be rendered.</exception>
    RenderedEmail Render(NotificationKind kind, int templateVersion, string culture, IReadOnlyDictionary<string, string> data, string? link);
}

/// <summary>The recipient and link of a security email (ADR-042 section 4). It never prints itself.</summary>
public sealed record SecurityEmailContent(string Recipient, string Link)
{
    public override string ToString() => "SecurityEmailContent";
}

/// <summary>What opening the protected content gave.</summary>
public sealed record UnprotectResult(SecurityEmailContent? Content)
{
    /// <summary>The ciphertext could not be read (for example the keys were lost). Distinct from a missing row.</summary>
    public bool Failed => Content is null;

    public static UnprotectResult Success(SecurityEmailContent content) => new(content);

    public static UnprotectResult Failure { get; } = new((SecurityEmailContent?)null);
}

/// <summary>The encryption of security-email content (ADR-042 section 4), purpose <c>Notification.SecurityEmailContent.v1</c>.</summary>
public interface ISecurityContentProtector
{
    byte[] Protect(SecurityEmailContent content);

    /// <summary>Never throws for a bad ciphertext: it returns <see cref="UnprotectResult.Failure" />.</summary>
    UnprotectResult Unprotect(byte[] ciphertext);
}

using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Application.Intake;

/// <summary>
/// The settings of the security-email intake (ADR-042 section 2). The origin list is empty by default, and an empty list refuses
/// every link: the rule is fail-closed, in Development too (the design allows no localhost exception).
/// </summary>
public sealed class SecurityEmailIntakeSettings
{
    /// <summary>The origins a link may point to, for example <c>https://accounts.example.test</c>. Required outside Development.</summary>
    public IReadOnlyList<string> AllowedLinkOrigins { get; init; } = [];

    /// <summary>The landing path of an email confirmation (Identity's <c>account/confirm-email</c>).</summary>
    public string ConfirmationPath { get; init; } = "/account/confirm-email";

    /// <summary>The landing path of a password reset (Identity's <c>account/reset-password</c>).</summary>
    public string ResetPath { get; init; } = "/account/reset-password";

    /// <summary>The culture of a new notification (<c>Notification:Templates:DefaultCulture</c>).</summary>
    public string DefaultCulture { get; init; } = "en";

    /// <summary>
    /// The configuration problems: the origin list is required outside Development, every origin must be a bare absolute
    /// <c>https</c> origin (no path, query, fragment or credentials), and both landing paths must be rooted.
    /// </summary>
    public IEnumerable<string> Validate(bool isDevelopment)
    {
        if (!isDevelopment && AllowedLinkOrigins.Count == 0)
        {
            yield return "Notification:SecurityEmails:AllowedLinkOrigins is required outside Development.";
        }

        foreach (var origin in AllowedLinkOrigins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || uri.UserInfo.Length > 0
                || uri.Query.Length > 0
                || uri.Fragment.Length > 0
                || uri.AbsolutePath != "/")
            {
                yield return "Notification:SecurityEmails:AllowedLinkOrigins may contain only absolute https origins without a path, query, fragment or credentials.";
                break;
            }
        }

        if (!ConfirmationPath.StartsWith('/') || !ResetPath.StartsWith('/'))
        {
            yield return "Notification:SecurityEmails:ConfirmationPath and ResetPath must start with '/'.";
        }
    }

    internal string PathOf(SecurityEmailPurpose purpose) => purpose == SecurityEmailPurpose.EmailConfirmation ? ConfirmationPath : ResetPath;
}

/// <summary>What the endpoint received. Every member is as parsed from the wire, so each can be missing or wrong.</summary>
/// <param name="ClientId">The caller's client ID from its token (never from the body).</param>
/// <param name="IdempotencyKey">The <c>Idempotency-Key</c> header.</param>
public sealed record SecurityEmailRequest(
    string ClientId,
    string? IdempotencyKey,
    Guid? DeliveryId,
    string? Purpose,
    string? Recipient,
    string? Link,
    DateTimeOffset? ExpiresAtUtc,
    string? CorrelationId)
{
    /// <summary>The request holds an address and a credential, so it never prints them.</summary>
    public override string ToString() => "SecurityEmailRequest";
}

public enum SecurityEmailResultKind
{
    /// <summary>A new notification was accepted (<c>202</c>).</summary>
    New = 0,

    /// <summary>The same key with the same content: the current state (<c>200</c>).</summary>
    Replay = 1,

    /// <summary>The same key with different content (<c>422 idempotency-key-reuse</c>, never <c>409</c>).</summary>
    KeyReuse = 2,

    /// <summary>A member is invalid (<c>400 validation-failed</c>); the errors name the member and never echo its value.</summary>
    Invalid = 3,
}

public sealed record SecurityEmailResult(
    SecurityEmailResultKind Kind,
    Guid? NotificationId = null,
    NotificationStatus? Status = null,
    IReadOnlyDictionary<string, string[]>? Errors = null);

/// <summary>
/// Accepts a security email from Identity (ADR-042 sections 1 to 4): validates, fingerprints, and inserts the notification with
/// its encrypted content in one write. It sends nothing and calls nobody: the worker does.
/// </summary>
public sealed class AcceptSecurityEmail(
    ISecurityEmailStore store,
    ISecurityContentProtector protector,
    IDatabaseClock clock,
    SecurityEmailIntakeSettings settings)
{
    public const int MaxRecipientLength = 254;

    public const int MaxLinkLength = 2048;

    public async Task<SecurityEmailResult> AcceptAsync(SecurityEmailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = await clock.GetUtcNowAsync(cancellationToken);

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var purposeKnown = NotificationEnumExtensions.TryParsePurpose(request.Purpose, out var purpose);

        if (request.DeliveryId is not { } deliveryId || deliveryId == Guid.Empty)
        {
            errors["deliveryId"] = ["deliveryId must be a GUID."];
        }

        if (!(Guid.TryParse(request.IdempotencyKey, out var key) && request.DeliveryId is { } id && key == id))
        {
            errors["Idempotency-Key"] = ["The Idempotency-Key header is required and must equal deliveryId."];
        }

        if (string.IsNullOrWhiteSpace(request.ClientId) || request.ClientId.Contains(':', StringComparison.Ordinal) || request.ClientId.Any(char.IsControl))
        {
            errors["clientId"] = ["The caller's client ID is not usable."];
        }

        if (!purposeKnown)
        {
            errors["purpose"] = ["purpose must be EmailConfirmation or PasswordReset."];
        }

        var recipient = NormalizeRecipient(request.Recipient);
        if (recipient is null)
        {
            errors["recipient"] = [$"recipient must be a valid email address of at most {MaxRecipientLength} characters."];
        }

        if (!purposeKnown || !IsAllowedLink(request.Link, purpose))
        {
            errors["link"] = purposeKnown
                ? ["link must be an absolute https URL of an allowed origin and the landing path of the purpose."]
                : ["link cannot be checked without a valid purpose."];
        }

        if (request.ExpiresAtUtc is { } expiresAt && expiresAt <= now)
        {
            errors["expiresAtUtc"] = ["expiresAtUtc must be in the future."];
        }

        if (errors.Count > 0)
        {
            return new SecurityEmailResult(SecurityEmailResultKind.Invalid, Errors: errors);
        }

        var idempotencyKey = IdempotencyKeys.Security(request.ClientId, request.DeliveryId!.Value);
        var fingerprint = Fingerprint(purpose, recipient!, request.Link!, request.ExpiresAtUtc);

        if (await store.FindAsync(idempotencyKey, cancellationToken) is { } existing)
        {
            return Answer(existing, fingerprint);
        }

        var kind = NotificationKind.ForPurpose(purpose);
        var notification = NotificationAggregate.Create(
            Guid.CreateVersion7(),
            kind,
            idempotencyKey,
            new NotificationOrigin(null, request.CorrelationId, request.CorrelationId),
            tenantId: null,
            orderId: null,
            recipientSubject: null,
            TemplateData.Empty,
            settings.DefaultCulture,
            now,
            request.ExpiresAtUtc);

        var ciphertext = protector.Protect(new SecurityEmailContent(recipient!, request.Link!));
        var added = await store.AddAsync(notification, ciphertext, fingerprint, cancellationToken);

        return added.Added
            ? new SecurityEmailResult(SecurityEmailResultKind.New, notification.Id, notification.Status)
            : Answer(added.Existing!, fingerprint);
    }

    /// <summary>
    /// The fingerprint of a request (ADR-042 section 3): the SHA-256 of the canonical purpose, normalized recipient, link and
    /// <c>expiresAtUtc</c>, in lower-case hex. The link carries a 256-bit token, so storing the hash does not store the address.
    /// </summary>
    public static string Fingerprint(SecurityEmailPurpose purpose, string normalizedRecipient, string link, DateTimeOffset? expiresAtUtc)
    {
        var canonical = string.Join(
            '\n',
            purpose.ToWireName(),
            normalizedRecipient,
            link,
            expiresAtUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? string.Empty);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <summary>The address as stored and compared: trimmed and lower-cased. <see langword="null" /> when it is not a plain address.</summary>
    public static string? NormalizeRecipient(string? recipient)
    {
        if (string.IsNullOrWhiteSpace(recipient))
        {
            return null;
        }

        var trimmed = recipient.Trim();
        if (trimmed.Length > MaxRecipientLength || trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>' or '"' or ','))
        {
            return null;
        }

        // MailAddress accepts display names and comments; only a bare address that parses to itself is a plain address.
        return MailAddress.TryCreate(trimmed, out var address) && string.Equals(address.Address, trimmed, StringComparison.Ordinal)
            && trimmed.Count(c => c == '@') == 1
            ? trimmed.ToLowerInvariant()
            : null;
    }

    private SecurityEmailResult Answer(ExistingSecurityEmail existing, string fingerprint) =>
        string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal)
            ? new SecurityEmailResult(SecurityEmailResultKind.Replay, existing.NotificationId, existing.Status)
            : new SecurityEmailResult(SecurityEmailResultKind.KeyReuse);

    private bool IsAllowedLink(string? link, SecurityEmailPurpose purpose)
    {
        if (string.IsNullOrWhiteSpace(link)
            || link.Length > MaxLinkLength
            || link.Any(char.IsControl)
            || !Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0
            || uri.Fragment.Length > 0)
        {
            return false;
        }

        if (!string.Equals(uri.AbsolutePath, settings.PathOf(purpose), StringComparison.Ordinal))
        {
            return false;
        }

        return settings.AllowedLinkOrigins.Any(origin => IsSameOrigin(origin, uri));
    }

    private static bool IsSameOrigin(string configured, Uri link) =>
        Uri.TryCreate(configured, UriKind.Absolute, out var origin)
        && origin.Scheme == Uri.UriSchemeHttps
        && string.Equals(origin.Host, link.Host, StringComparison.OrdinalIgnoreCase)
        && origin.Port == link.Port;
}

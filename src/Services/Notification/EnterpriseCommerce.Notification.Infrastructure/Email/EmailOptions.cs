using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using MimeKit;

namespace EnterpriseCommerce.Notification.Infrastructure.Email;

/// <summary>The email provider kinds of <c>Notification:Email:Provider</c> (ADR-041 section 6). There is no default.</summary>
internal enum EmailProviderKind
{
    /// <summary>A real SMTP server, always over TLS.</summary>
    Smtp = 1,

    /// <summary>The same adapter against a local mail catcher, with no TLS and no authentication. Development only.</summary>
    DevelopmentSink = 2,
}

/// <summary>How the connection is secured (ADR-041 section 6).</summary>
internal enum SmtpSecurity
{
    /// <summary>No TLS. Only the development sink may use it.</summary>
    None = 0,

    StartTls = 1,

    SslOnConnect = 2,
}

/// <summary>
/// The settings of <c>Notification:Email</c>, as bound. Strings stay strings, so a mistake is a validation message and not a
/// binder exception. <see cref="Evaluate" /> turns them into <see cref="EmailSettings" /> or the list of errors.
/// </summary>
internal sealed class EmailOptions
{
    public const string SectionName = "Notification:Email";

    public const int MaxFromNameLength = 100;

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The Compose host name of the development mail catcher, accepted besides loopback.</summary>
    public const string ComposeSinkHost = "mailpit";

    /// <summary><c>Smtp</c> or <c>DevelopmentSink</c>. No default: without it the "not configured" sender refuses every message (Development only).</summary>
    public string? Provider { get; set; }

    public string? Host { get; set; }

    /// <summary>The SMTP port. There is no default, because it depends on <see cref="Security" />.</summary>
    public int Port { get; set; }

    /// <summary><c>StartTls</c>, <c>SslOnConnect</c> or (the development sink only) <c>None</c>.</summary>
    public string? Security { get; set; }

    public string? Username { get; set; }

    /// <summary>The SMTP account's secret. Environment or secrets store only; no committed configuration holds a value.</summary>
    public string? Secret { get; set; }

    public string? FromAddress { get; set; }

    public string? FromName { get; set; }

    /// <summary>The overall bound of one send and the timeout of every command. 1 second to 5 minutes.</summary>
    public TimeSpan Timeout { get; set; } = DefaultTimeout;

    /// <summary>
    /// Validates the settings for the environment. Returns the errors (none when valid) and the parsed settings, which are
    /// <see langword="null" /> when no provider is configured (valid in Development only).
    /// </summary>
    public (EmailSettings? Settings, IReadOnlyList<string> Errors) Evaluate(bool isDevelopment)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(Provider))
        {
            if (!isDevelopment)
            {
                errors.Add($"{SectionName}:Provider is required outside Development and must be Smtp.");
            }

            // Development with no provider is valid: the "not configured" sender refuses, and a notification waits for an operator.
            return (null, errors);
        }

        if (!TryParseName<EmailProviderKind>(Provider, out var provider))
        {
            errors.Add($"{SectionName}:Provider must be Smtp or DevelopmentSink.");
            return (null, errors);
        }

        if (provider == EmailProviderKind.DevelopmentSink && !isDevelopment)
        {
            errors.Add($"{SectionName}:Provider DevelopmentSink is refused outside Development.");
            return (null, errors);
        }

        if (!string.IsNullOrWhiteSpace(Security) && !TryParseName<SmtpSecurity>(Security, out _))
        {
            errors.Add($"{SectionName}:Security must be StartTls, SslOnConnect or None.");
        }

        var security = TryParseName<SmtpSecurity>(Security, out var parsed) ? parsed : (SmtpSecurity?)null;
        if (security is null && string.IsNullOrWhiteSpace(Security))
        {
            errors.Add($"{SectionName}:Security is required.");
        }

        if (string.IsNullOrWhiteSpace(Host) || Host.Any(char.IsControl) || Host.Any(char.IsWhiteSpace))
        {
            errors.Add($"{SectionName}:Host is required.");
        }

        if (Port is < 1 or > 65535)
        {
            errors.Add($"{SectionName}:Port must be 1 to 65535.");
        }

        if (Timeout < MinTimeout || Timeout > MaxTimeout)
        {
            errors.Add($"{SectionName}:Timeout must be 1 second to 5 minutes.");
        }

        var fromDomain = ValidateFrom(errors);

        var hasUsername = !string.IsNullOrEmpty(Username);
        var hasSecret = !string.IsNullOrEmpty(Secret);

        if (provider == EmailProviderKind.DevelopmentSink)
        {
            if (security is not null and not SmtpSecurity.None)
            {
                errors.Add($"{SectionName}:Security must be None for DevelopmentSink.");
            }

            if (hasUsername || hasSecret)
            {
                errors.Add($"{SectionName}:Username and Secret must not be set for DevelopmentSink.");
            }

            if (!IsLocalSinkHost(Host))
            {
                errors.Add($"{SectionName}:Host must be localhost, a loopback address or {ComposeSinkHost} for DevelopmentSink.");
            }
        }
        else
        {
            if (security is SmtpSecurity.None)
            {
                errors.Add($"{SectionName}:Security must be StartTls or SslOnConnect for Smtp.");
            }

            if (hasUsername != hasSecret)
            {
                errors.Add($"{SectionName}:Username and Secret must be set together.");
            }

            if (!isDevelopment && !(hasUsername && hasSecret))
            {
                errors.Add($"{SectionName}:Username and Secret are required outside Development.");
            }
        }

        if (errors.Count > 0 || security is null || fromDomain is null)
        {
            return (null, errors);
        }

        var settings = new EmailSettings(
            provider,
            Host!,
            Port,
            security.Value,
            hasUsername ? Username : null,
            hasSecret ? Secret : null,
            FromAddress!,
            string.IsNullOrWhiteSpace(FromName) ? null : FromName,
            fromDomain,
            Timeout);
        return (settings, errors);
    }

    /// <summary>Parses a member name, case-insensitively. A number is not a name: <c>Enum.TryParse</c> would accept <c>"1"</c>.</summary>
    private static bool TryParseName<T>(string? value, out T result)
        where T : struct, Enum
    {
        result = default;
        return value is not null && Enum.GetNames<T>().Contains(value, StringComparer.OrdinalIgnoreCase) && Enum.TryParse(value, ignoreCase: true, out result);
    }

    /// <summary>Whether the host is the development sink's: <c>localhost</c>, a loopback address or the Compose host name.</summary>
    public static bool IsLocalSinkHost(string? host) =>
        !string.IsNullOrWhiteSpace(host)
        && (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, ComposeSinkHost, StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)));

    private string? ValidateFrom(List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(FromAddress)
            || FromAddress.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || !MailboxAddress.TryParse(FromAddress, out var mailbox)
            || !string.Equals(mailbox.Address, FromAddress, StringComparison.Ordinal)
            || mailbox.Domain.Length == 0
            || mailbox.LocalPart.Length == 0)
        {
            errors.Add($"{SectionName}:FromAddress must be an address such as notifications@example.com.");
            return null;
        }

        if (FromName is { Length: > MaxFromNameLength } || FromName?.Any(char.IsControl) == true)
        {
            errors.Add($"{SectionName}:FromName must be at most {MaxFromNameLength} characters without control characters.");
        }

        return mailbox.Domain;
    }
}

/// <summary>The validated email settings. It never prints the secret.</summary>
internal sealed record EmailSettings(
    EmailProviderKind Provider,
    string Host,
    int Port,
    SmtpSecurity Security,
    string? Username,
    string? Secret,
    string FromAddress,
    string? FromName,
    string FromDomain,
    TimeSpan Timeout)
{
    public override string ToString() => $"EmailSettings {Provider} {Host}:{Port} {Security}";
}

/// <summary>
/// The validation of <see cref="EmailOptions" />, with the host's environment. A host always has one; a bare service collection
/// does not, and then the strictest rules (outside Development) apply: the check fails closed.
/// </summary>
internal sealed class EmailOptionsValidator(IServiceProvider services) : IValidateOptions<EmailOptions>
{
    public ValidateOptionsResult Validate(string? name, EmailOptions options)
    {
        var errors = options.Evaluate(IsDevelopment(services)).Errors;
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    public static bool IsDevelopment(IServiceProvider services) =>
        services.GetService(typeof(IHostEnvironment)) is IHostEnvironment environment && environment.IsDevelopment();
}

/// <summary>
/// The validated settings, or <see langword="null" /> when no provider is configured (Development only). Reading it throws when
/// the options are invalid, so a host that reads it at startup refuses to start.
/// </summary>
internal sealed class EmailConfiguration(IOptions<EmailOptions> options, IServiceProvider services)
{
    public EmailSettings? Settings { get; } = options.Value.Evaluate(EmailOptionsValidator.IsDevelopment(services)).Settings;

    public bool IsConfigured => Settings is not null;
}

/// <summary>
/// Readiness (ADR-041 section 6): the email configuration is valid. It never connects to the provider: an unreachable server
/// delays delivery and must not take the API out of rotation. Development with no provider is valid; <c>/health/delivery</c>
/// shows what that costs (notifications that need an operator).
/// </summary>
internal sealed class EmailConfigurationHealthCheck(IServiceProvider services) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            _ = services.GetRequiredService<EmailConfiguration>().Settings;
            return Task.FromResult(HealthCheckResult.Healthy());
        }
        catch (OptionsValidationException)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("The email configuration is invalid."));
        }
    }
}

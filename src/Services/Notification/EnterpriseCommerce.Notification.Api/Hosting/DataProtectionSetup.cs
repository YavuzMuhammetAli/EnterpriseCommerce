using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace EnterpriseCommerce.Notification.Api.Hosting;

/// <summary>
/// Notification's ASP.NET Core Data Protection key ring (section <c>Notification:DataProtection</c>, ADR-042 section 4). It
/// encrypts the recipient and link of security emails. Outside Development the keys persist in a directory every instance
/// shares, encrypted at rest with a certificate; a key ring that is lost fails the pending security emails
/// (<c>content-unavailable</c>), so there is no silent fallback to ephemeral keys.
/// </summary>
internal sealed class NotificationDataProtectionSettings
{
    public const string SectionName = "Notification:DataProtection";

    /// <summary>Isolates Notification's key ring and payloads from every other application.</summary>
    public const string ApplicationName = "EnterpriseCommerce.Notification";

    /// <summary>The only implemented provider: a directory shared by every instance, keys encrypted with a certificate.</summary>
    public const string FileSystemProvider = "FileSystem";

    public string Provider { get; set; } = FileSystemProvider;

    /// <summary>The key directory, shared by every instance of one environment (a protected volume). Required outside Development.</summary>
    public string? KeyDirectory { get; set; }

    /// <summary>A PKCS#12 file whose certificate encrypts the keys at rest. Required outside Development. Never committed.</summary>
    public string? KeyEncryptionCertificatePath { get; set; }

    public string? KeyEncryptionCertificatePassphrase { get; set; }

    /// <summary>
    /// During a certificate rotation: a PKCS#12 file with the previous certificate. Keys that it protects stay readable, and new
    /// keys are protected with <see cref="KeyEncryptionCertificatePath" />. Remove it once no key it protects is in use. Never committed.
    /// </summary>
    public string? PreviousKeyEncryptionCertificatePath { get; set; }

    public string? PreviousKeyEncryptionCertificatePassphrase { get; set; }
}

internal static class DataProtectionSetup
{
    public static WebApplicationBuilder AddNotificationDataProtection(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var settings = builder.Configuration.GetSection(NotificationDataProtectionSettings.SectionName).Get<NotificationDataProtectionSettings>() ?? new();
        Configure(builder.Services, settings, builder.Environment.IsDevelopment());
        return builder;
    }

    /// <summary>Configures Data Protection or throws. In Development without a directory the framework's own per-user key store is used.</summary>
    public static void Configure(IServiceCollection services, NotificationDataProtectionSettings settings, bool isDevelopment)
    {
        var errors = Validate(settings, isDevelopment).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid Notification Data Protection configuration: " + string.Join(" ", errors));
        }

        var dataProtection = services.AddDataProtection().SetApplicationName(NotificationDataProtectionSettings.ApplicationName);
        if (!string.IsNullOrWhiteSpace(settings.KeyDirectory))
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(Environment.ExpandEnvironmentVariables(settings.KeyDirectory)));
        }

        if (!string.IsNullOrWhiteSpace(settings.KeyEncryptionCertificatePath))
        {
            // The same certificate also decrypts: ASP.NET Core registers it for decryption, no certificate store needed.
            dataProtection.ProtectKeysWithCertificate(LoadCertificate(settings, settings.KeyEncryptionCertificatePath!, settings.KeyEncryptionCertificatePassphrase, nameof(settings.KeyEncryptionCertificatePath)));
        }

        if (!string.IsNullOrWhiteSpace(settings.PreviousKeyEncryptionCertificatePath))
        {
            // Rotation: keys encrypted under the previous certificate are still decrypted; nothing new is encrypted with it.
            dataProtection.UnprotectKeysWithAnyCertificate(LoadCertificate(settings, settings.PreviousKeyEncryptionCertificatePath, settings.PreviousKeyEncryptionCertificatePassphrase, nameof(settings.PreviousKeyEncryptionCertificatePath)));
        }
    }

    public static IEnumerable<string> Validate(NotificationDataProtectionSettings settings, bool isDevelopment)
    {
        if (!string.Equals(settings.Provider, NotificationDataProtectionSettings.FileSystemProvider, StringComparison.Ordinal))
        {
            yield return $"{NotificationDataProtectionSettings.SectionName}:Provider '{settings.Provider}' is not implemented; only '{NotificationDataProtectionSettings.FileSystemProvider}' is available.";
        }

        if (!isDevelopment)
        {
            if (string.IsNullOrWhiteSpace(settings.KeyDirectory))
            {
                yield return $"{NotificationDataProtectionSettings.SectionName}:KeyDirectory is required outside Development (shared by every Notification instance).";
            }

            if (string.IsNullOrWhiteSpace(settings.KeyEncryptionCertificatePath))
            {
                yield return $"{NotificationDataProtectionSettings.SectionName}:KeyEncryptionCertificatePath is required outside Development (keys are encrypted at rest).";
            }
        }
        else if (!string.IsNullOrWhiteSpace(settings.KeyEncryptionCertificatePath) && string.IsNullOrWhiteSpace(settings.KeyDirectory))
        {
            yield return $"{NotificationDataProtectionSettings.SectionName}:KeyEncryptionCertificatePath needs a KeyDirectory.";
        }

        if (!string.IsNullOrWhiteSpace(settings.PreviousKeyEncryptionCertificatePath) && string.IsNullOrWhiteSpace(settings.KeyEncryptionCertificatePath))
        {
            yield return $"{NotificationDataProtectionSettings.SectionName}:PreviousKeyEncryptionCertificatePath needs a KeyEncryptionCertificatePath (the certificate that protects new keys).";
        }
    }

    private static X509Certificate2 LoadCertificate(NotificationDataProtectionSettings settings, string configuredPath, string? passphrase, string settingName)
    {
        var path = Environment.ExpandEnvironmentVariables(configuredPath);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Invalid Notification Data Protection configuration: {NotificationDataProtectionSettings.SectionName}:{settingName} does not name an existing file.");
        }

        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadPkcs12FromFile(path, passphrase);
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException($"Invalid Notification Data Protection configuration: {NotificationDataProtectionSettings.SectionName}:{settingName} is not a readable PKCS#12 file (or its password is wrong).");
        }

        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException($"Invalid Notification Data Protection configuration: {NotificationDataProtectionSettings.SectionName}:{settingName} has no private key.");
        }

        // Only the active certificate must be valid: an expired previous certificate still decrypts the keys it protected.
        if (settingName == nameof(NotificationDataProtectionSettings.KeyEncryptionCertificatePath) && certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
        {
            certificate.Dispose();
            throw new InvalidOperationException($"Invalid Notification Data Protection configuration: {NotificationDataProtectionSettings.SectionName}:KeyEncryptionCertificatePath has expired.");
        }

        return certificate;
    }
}

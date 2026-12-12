using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using EnterpriseCommerce.Notification.Api.Hosting;
using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseCommerce.Notification.IntegrationTests.Security;

/// <summary>
/// The encryption of security-email content (ADR-042 section 4): Data Protection with the purpose
/// <c>Notification.SecurityEmailContent.v1</c> and a persisted key ring that every instance shares.
/// </summary>
public sealed class SecurityContentProtectionTests : IDisposable
{
    private static readonly SecurityEmailContent Content = new("ada@example.test", "https://accounts.example.test/account/confirm-email?token=s3cret-t0ken");

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ec-notification-dp-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static DataProtectionSecurityContentProtector ProtectorOver(IDataProtectionProvider provider) => new(provider);

    private IDataProtectionProvider RingAt(string name) =>
        DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_directory, name)), options => options.SetApplicationName(NotificationDataProtectionSettings.ApplicationName));

    [Fact]
    public void TheContent_RoundTrips_AndTheCiphertextHoldsNoPlaintext()
    {
        var protector = ProtectorOver(RingAt("ring"));

        var ciphertext = protector.Protect(Content);
        var opened = protector.Unprotect(ciphertext);

        Assert.False(opened.Failed);
        Assert.Equal((Content.Recipient, Content.Link), (opened.Content!.Recipient, opened.Content.Link));
        var text = Encoding.UTF8.GetString(ciphertext) + Convert.ToBase64String(ciphertext);
        Assert.DoesNotContain("example.test", text, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", text, StringComparison.Ordinal);
        Assert.InRange(ciphertext.Length, 1, 4096);
    }

    [Fact]
    public void ALongestAllowedContent_FitsTheColumn()
    {
        var protector = ProtectorOver(RingAt("ring"));
        var longest = new SecurityEmailContent(new string('a', 242) + "@example.test", "https://accounts.example.test/account/confirm-email?token=" + new string('t', 2048 - 59 - 56) + "&x=%2B%26");

        Assert.True(protector.Protect(longest).Length <= 4096);
    }

    [Fact]
    public void AnotherInstanceOfTheSameKeyRing_ReadsWhatOneWrote()
    {
        var writer = ProtectorOver(RingAt("shared"));
        var reader = ProtectorOver(RingAt("shared"));

        var opened = reader.Unprotect(writer.Protect(Content));

        Assert.False(opened.Failed);
        Assert.Equal(Content.Recipient, opened.Content!.Recipient);
    }

    [Fact]
    public void AnotherKeyRing_CannotOpenIt_AndDoesNotThrow()
    {
        var ciphertext = ProtectorOver(RingAt("ring-a")).Protect(Content);

        var opened = ProtectorOver(RingAt("ring-b")).Unprotect(ciphertext);

        Assert.True(opened.Failed);
        Assert.Null(opened.Content);
    }

    [Fact]
    public void DamagedOrForeignBytes_AreAFailure_NotAnException()
    {
        var protector = ProtectorOver(RingAt("ring"));
        var ciphertext = protector.Protect(Content);
        var damaged = (byte[])ciphertext.Clone();
        damaged[^1] ^= 0xFF;

        Assert.True(protector.Unprotect(damaged).Failed);
        Assert.True(protector.Unprotect(ciphertext[..10]).Failed);
        Assert.True(protector.Unprotect([]).Failed);
        Assert.True(protector.Unprotect([1, 2, 3, 4]).Failed);
        Assert.True(protector.Unprotect(Encoding.UTF8.GetBytes("{\"Recipient\":\"x\",\"Link\":\"y\"}")).Failed);
    }

    [Fact]
    public void AnotherPurpose_CannotOpenIt()
    {
        var provider = RingAt("ring");
        var ciphertext = ProtectorOver(provider).Protect(Content);

        var otherPurpose = provider.CreateProtector("Notification.SecurityEmailContent.v2");

        Assert.ThrowsAny<CryptographicException>(() => otherPurpose.Unprotect(ciphertext));
        Assert.Equal("Notification.SecurityEmailContent.v1", DataProtectionSecurityContentProtector.Purpose);
    }

    [Fact]
    public void TheContent_NeverPrintsItself()
    {
        Assert.DoesNotContain("example.test", Content.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", $"{Content}", StringComparison.Ordinal);
    }

    // ---- The host's key ring: persisted in a directory and encrypted at rest with a certificate ----

    private string NewCertificate(string name, string password)
    {
        Directory.CreateDirectory(_directory);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var path = Path.Combine(_directory, name + ".pfx");
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
        return path;
    }

    private static ServiceProvider HostRing(string keyDirectory, string certificatePath, string password)
    {
        var services = new ServiceCollection();
        DataProtectionSetup.Configure(
            services,
            new NotificationDataProtectionSettings { KeyDirectory = keyDirectory, KeyEncryptionCertificatePath = certificatePath, KeyEncryptionCertificatePassphrase = password },
            isDevelopment: false);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void TheHostsKeyRing_Persists_IsEncryptedAtRest_AndSurvivesARestart()
    {
        var keys = Path.Combine(_directory, "keys");
        var certificate = NewCertificate("ring-cert", "pw-1");
        byte[] ciphertext;
        using (var first = HostRing(keys, certificate, "pw-1"))
        {
            ciphertext = ProtectorOver(first.GetRequiredService<IDataProtectionProvider>()).Protect(Content);
        }

        var keyFiles = Directory.GetFiles(keys, "key-*.xml");
        Assert.NotEmpty(keyFiles);
        Assert.All(keyFiles, file =>
        {
            var xml = File.ReadAllText(file);
            Assert.Contains("encryptedKey", xml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("masterKey", xml, StringComparison.OrdinalIgnoreCase);
        });

        // A restart (a new instance on the same directory and certificate) reads what the first one wrote.
        using var second = HostRing(keys, certificate, "pw-1");
        var opened = ProtectorOver(second.GetRequiredService<IDataProtectionProvider>()).Unprotect(ciphertext);
        Assert.False(opened.Failed);
        Assert.Equal(Content.Link, opened.Content!.Link);
    }

    [Fact]
    public void AnotherCertificate_CannotReadTheKeyRing_SoTheContentIsUnavailable()
    {
        var keys = Path.Combine(_directory, "keys");
        byte[] ciphertext;
        using (var first = HostRing(keys, NewCertificate("cert-a", "pw"), "pw"))
        {
            ciphertext = ProtectorOver(first.GetRequiredService<IDataProtectionProvider>()).Protect(Content);
        }

        using var other = HostRing(keys, NewCertificate("cert-b", "pw"), "pw");

        Assert.True(ProtectorOver(other.GetRequiredService<IDataProtectionProvider>()).Unprotect(ciphertext).Failed);
    }

    [Fact]
    public void AfterARotation_TheKeysOfThePreviousCertificate_StillOpenTheContent()
    {
        var keys = Path.Combine(_directory, "keys");
        var certificateA = NewCertificate("rotation-a", "pw-a");
        var certificateB = NewCertificate("rotation-b", "pw-b");
        byte[] ciphertext;
        using (var first = HostRing(keys, certificateA, "pw-a"))
        {
            ciphertext = ProtectorOver(first.GetRequiredService<IDataProtectionProvider>()).Protect(Content);
        }

        // B is the active certificate and A the previous one: the ring written under A is still read.
        var services = new ServiceCollection();
        DataProtectionSetup.Configure(
            services,
            new NotificationDataProtectionSettings
            {
                KeyDirectory = keys,
                KeyEncryptionCertificatePath = certificateB,
                KeyEncryptionCertificatePassphrase = "pw-b",
                PreviousKeyEncryptionCertificatePath = certificateA,
                PreviousKeyEncryptionCertificatePassphrase = "pw-a",
            },
            isDevelopment: false);
        using var rotated = services.BuildServiceProvider();
        var opened = ProtectorOver(rotated.GetRequiredService<IDataProtectionProvider>()).Unprotect(ciphertext);

        Assert.False(opened.Failed);
        Assert.Equal(Content.Link, opened.Content!.Link);
    }

    [Fact]
    public void ThePreviousCertificate_NeedsAnActiveOne_AndMustBeReadable()
    {
        Assert.Contains(
            DataProtectionSetup.Validate(new NotificationDataProtectionSettings { KeyDirectory = _directory, PreviousKeyEncryptionCertificatePath = "/old.pfx" }, isDevelopment: true),
            e => e.Contains("PreviousKeyEncryptionCertificatePath needs a KeyEncryptionCertificatePath", StringComparison.Ordinal));

        var active = NewCertificate("active", "pw");
        var failure = Assert.Throws<InvalidOperationException>(() =>
            DataProtectionSetup.Configure(
                new ServiceCollection(),
                new NotificationDataProtectionSettings
                {
                    KeyDirectory = _directory,
                    KeyEncryptionCertificatePath = active,
                    KeyEncryptionCertificatePassphrase = "pw",
                    PreviousKeyEncryptionCertificatePath = Path.Combine(_directory, "absent-previous.pfx"),
                },
                isDevelopment: false));
        Assert.Contains("PreviousKeyEncryptionCertificatePath", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSettings_AreValidated_AndOutsideDevelopmentAKeyDirectoryAndACertificateAreRequired()
    {
        Assert.Empty(DataProtectionSetup.Validate(new NotificationDataProtectionSettings(), isDevelopment: true));
        Assert.Empty(DataProtectionSetup.Validate(new NotificationDataProtectionSettings { KeyDirectory = "/keys" }, isDevelopment: true));

        var errors = DataProtectionSetup.Validate(new NotificationDataProtectionSettings(), isDevelopment: false).ToList();
        Assert.Contains(errors, e => e.Contains("KeyDirectory is required", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("KeyEncryptionCertificatePath is required", StringComparison.Ordinal));

        Assert.Contains(
            DataProtectionSetup.Validate(new NotificationDataProtectionSettings { KeyEncryptionCertificatePath = "/c.pfx" }, isDevelopment: true),
            e => e.Contains("needs a KeyDirectory", StringComparison.Ordinal));
        Assert.Contains(
            DataProtectionSetup.Validate(new NotificationDataProtectionSettings { Provider = "AzureBlob" }, isDevelopment: true),
            e => e.Contains("not implemented", StringComparison.Ordinal));
    }

    [Fact]
    public void AnInvalidSetting_RefusesToConfigure_WithoutLeakingThePassword()
    {
        var services = new ServiceCollection();
        var missing = Assert.Throws<InvalidOperationException>(() =>
            DataProtectionSetup.Configure(services, new NotificationDataProtectionSettings(), isDevelopment: false));
        Assert.Contains("Notification:DataProtection", missing.Message, StringComparison.Ordinal);

        var certificate = NewCertificate("pw-cert", "right-password");
        var wrongPassword = Assert.Throws<InvalidOperationException>(() =>
            DataProtectionSetup.Configure(
                services,
                new NotificationDataProtectionSettings { KeyDirectory = _directory, KeyEncryptionCertificatePath = certificate, KeyEncryptionCertificatePassphrase = "wrong-password" },
                isDevelopment: false));
        Assert.DoesNotContain("wrong-password", wrongPassword.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("right-password", wrongPassword.Message, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() =>
            DataProtectionSetup.Configure(
                services,
                new NotificationDataProtectionSettings { KeyDirectory = _directory, KeyEncryptionCertificatePath = Path.Combine(_directory, "absent.pfx") },
                isDevelopment: false));
    }
}

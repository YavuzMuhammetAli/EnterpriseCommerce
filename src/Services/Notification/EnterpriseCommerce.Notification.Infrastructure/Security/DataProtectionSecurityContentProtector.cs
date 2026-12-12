using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using EnterpriseCommerce.Notification.Application.Delivery;
using Microsoft.AspNetCore.DataProtection;

namespace EnterpriseCommerce.Notification.Infrastructure.Security;

/// <summary>
/// Encrypts the recipient and the link of a security email with ASP.NET Core Data Protection (ADR-042 section 4). The key ring
/// is the host's: it is persisted and shared by every instance, so any instance reads what another wrote. The purpose string
/// isolates these payloads from every other Data Protection use.
/// </summary>
/// <remarks>
/// Opening a ciphertext never throws past the port: a payload that cannot be read (the keys were lost, the data is damaged, or
/// it is not ours) is <see cref="UnprotectResult.Failure" />, and the processor fails the notification with
/// <c>content-unavailable</c>. Nothing here logs, and no exception text (which could carry nothing sensitive, but is not needed) is kept.
/// </remarks>
internal sealed class DataProtectionSecurityContentProtector : ISecurityContentProtector
{
    /// <summary>The purpose string: bump the suffix to retire the format.</summary>
    public const string Purpose = "Notification.SecurityEmailContent.v1";

    // Relaxed escaping keeps a link short; the JSON is data inside ciphertext, never HTML.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IDataProtector _protector;

    public DataProtectionSecurityContentProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _protector = provider.CreateProtector(Purpose);
    }

    public byte[] Protect(SecurityEmailContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(new Payload(content.Recipient, content.Link), Json);
        try
        {
            return _protector.Protect(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public UnprotectResult Unprotect(byte[] ciphertext)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        byte[]? plaintext = null;
        try
        {
            plaintext = _protector.Unprotect(ciphertext);
            var payload = JsonSerializer.Deserialize<Payload>(plaintext, Json);
            return payload is { Recipient.Length: > 0, Link.Length: > 0 }
                ? UnprotectResult.Success(new SecurityEmailContent(payload.Recipient, payload.Link))
                : UnprotectResult.Failure;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or ArgumentException or InvalidOperationException)
        {
            return UnprotectResult.Failure;
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    private sealed record Payload(string Recipient, string Link)
    {
        public override string ToString() => "Payload";
    }
}

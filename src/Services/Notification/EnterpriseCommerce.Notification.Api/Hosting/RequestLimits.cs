using Microsoft.AspNetCore.Mvc;

namespace EnterpriseCommerce.Notification.Api.Hosting;

/// <summary>Request size limits of the Notification API (the Catalog convention, ADR-024 section 14).</summary>
internal static class RequestLimits
{
    /// <summary>The largest accepted request body: 64 KiB (NOTIFICATION_API_CONTRACT.md section 1).</summary>
    public const long MaxRequestBodyBytes = 64 * 1024;

    /// <summary>The largest accepted body of the security-email intake: 8 KiB (ADR-042 section 2).</summary>
    public const long MaxSecurityEmailBodyBytes = 8 * 1024;

    /// <summary>Applies the limit to every endpoint of a group; Kestrel also enforces it for the whole host.</summary>
    public static TBuilder WithRequestSizeLimit<TBuilder>(this TBuilder builder, long maxBytes = MaxRequestBodyBytes)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new RequestSizeLimitAttribute(maxBytes));
}

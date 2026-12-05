using Microsoft.AspNetCore.Mvc;

namespace EnterpriseCommerce.Fulfillment.Api.Hosting;

/// <summary>Request size limits of the Fulfillment API (the Catalog convention, ADR-024 section 14).</summary>
internal static class RequestLimits
{
    /// <summary>The largest accepted request body: 64 KiB, far above the largest valid fulfillment command.</summary>
    public const long MaxRequestBodyBytes = 64 * 1024;

    /// <summary>Applies the limit to every endpoint of a group; Kestrel also enforces it for the whole host.</summary>
    public static TBuilder WithRequestSizeLimit<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new RequestSizeLimitAttribute(MaxRequestBodyBytes));
}

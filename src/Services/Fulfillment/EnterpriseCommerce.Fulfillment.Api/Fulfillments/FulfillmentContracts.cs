using System.Text.Json.Serialization;
using EnterpriseCommerce.Fulfillment.Application.Common;

namespace EnterpriseCommerce.Fulfillment.Api.Fulfillments;

/// <summary><c>PUT .../shipment</c> body (FULFILLMENT_API_CONTRACT.md section 5.1). A member the contract does not define is refused.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ShipmentBody(string? CarrierName, string? TrackingReference, string? Note);

/// <summary><c>PUT .../shipment/tracking</c> body (section 5.2).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TrackingBody(string? TrackingReference);

/// <summary>A paged collection (docs/api/README.md).</summary>
internal sealed record PageResponse<T>(IReadOnlyList<T> Items, int Page, int PageSize, long TotalCount)
{
    public static PageResponse<T> Of(Page<T> page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return new PageResponse<T>([.. page.Items], page.PageNumber, page.PageSize, page.TotalCount);
    }
}

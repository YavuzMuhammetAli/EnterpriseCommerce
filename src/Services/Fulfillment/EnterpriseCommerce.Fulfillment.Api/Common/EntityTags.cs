using System.Globalization;
using EnterpriseCommerce.Fulfillment.Application.Common;

namespace EnterpriseCommerce.Fulfillment.Api.Common;

/// <summary>
/// <c>ETag</c> and <c>If-Match</c> of a fulfillment (FULFILLMENT_API_CONTRACT.md section 2.3): the tag is the quoted
/// version, <c>"6"</c>. Only a single, strong, quoted positive integer is a precondition; anything else that is present is
/// malformed, so a client bug is never mistaken for a lost answer.
/// </summary>
internal static class EntityTags
{
    public static string Of(int version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

    public static EntityTagPrecondition ReadIfMatch(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = request.Headers.IfMatch;
        if (values.Count == 0)
        {
            return EntityTagPrecondition.Missing;
        }

        if (values.Count != 1 || values[0] is not { Length: >= 3 } value
            || value[0] != '"' || value[^1] != '"'
            || value.AsSpan(1, value.Length - 2).ContainsAnyExceptInRange('0', '9')
            || !int.TryParse(value.AsSpan(1, value.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version < 1)
        {
            return EntityTagPrecondition.Malformed;
        }

        return EntityTagPrecondition.ForVersion(version);
    }
}

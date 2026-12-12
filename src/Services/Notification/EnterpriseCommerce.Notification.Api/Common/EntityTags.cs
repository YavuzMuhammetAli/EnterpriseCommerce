using System.Globalization;
using EnterpriseCommerce.Notification.Application.Common;

namespace EnterpriseCommerce.Notification.Api.Common;

/// <summary>
/// <c>ETag</c> and <c>If-Match</c> of the preferences (NOTIFICATION_API_CONTRACT.md section 4): the tag is the quoted
/// version, <c>"3"</c>. A subject that never changed anything has the version <c>0</c> and so the tag <c>"0"</c>. Only a
/// single, strong, quoted non-negative integer is a precondition; anything else that is present (weak, wildcard, a list,
/// a number out of range) is malformed, so a client bug is never mistaken for a lost update.
/// </summary>
internal static class EntityTags
{
    public static string Of(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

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
            || !long.TryParse(value.AsSpan(1, value.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
        {
            return EntityTagPrecondition.Malformed;
        }

        return EntityTagPrecondition.ForVersion(version);
    }
}

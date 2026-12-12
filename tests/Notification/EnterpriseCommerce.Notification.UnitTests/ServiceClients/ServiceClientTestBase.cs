using System.Net;
using System.Text.Json;

namespace EnterpriseCommerce.Notification.UnitTests.ServiceClients;

/// <summary>What every client of the internal APIs shares: the status matrix of its transport (ADR-043 section 4).</summary>
internal static class Transport
{
    /// <summary>The statuses that give no usable answer: a deferral, never a decision.</summary>
    public static IEnumerable<HttpStatusCode> UnusableStatuses { get; } =
    [
        HttpStatusCode.Forbidden,
        HttpStatusCode.Conflict,
        HttpStatusCode.InternalServerError,
        HttpStatusCode.BadGateway,
        HttpStatusCode.ServiceUnavailable,
        HttpStatusCode.TooManyRequests,
        HttpStatusCode.BadRequest,
    ];

    public static TheoryData<HttpStatusCode> UnusableStatusData()
    {
        var data = new TheoryData<HttpStatusCode>();
        foreach (var status in UnusableStatuses)
        {
            data.Add(status);
        }

        return data;
    }

    /// <summary>A body of the given JSON with one member removed, or one member replaced.</summary>
    public static string Without(string json, string member)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node.Remove(member);
        return node.ToJsonString();
    }

    public static string With(string json, string member, System.Text.Json.Nodes.JsonNode? value)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node[member] = value;
        return node.ToJsonString();
    }

    public static string Oversized(int bytes) => "{\"padding\":\"" + new string('x', bytes) + "\"}";

    public static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}

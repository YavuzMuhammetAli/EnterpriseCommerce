using System.Text.Json;
using Corvus.Json;
using ValidatorSchema = Corvus.Json.Validator.JsonSchema;

namespace EnterpriseCommerce.Notification.UnitTests.Messaging;

/// <summary>The committed event schemas under <c>docs/events/schemas</c> that Notification consumes, with <c>format</c> asserted.</summary>
internal static class EventSchemas
{
    /// <summary>The event types Notification handles, with their producer folder.</summary>
    public static readonly IReadOnlyList<(string EventType, string Folder)> Handled =
    [
        ("OrderConfirmed", "order"),
        ("OrderExpired", "order"),
        ("PaymentFailed", "payment"),
        ("ShipmentDispatched", "fulfillment"),
        ("FulfillmentDelivered", "fulfillment"),
        ("FulfillmentCancelled", "fulfillment"),
    ];

    private static readonly Lazy<string> SchemaRoot = new(() =>
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "EnterpriseCommerce.sln")))
            {
                return Path.Combine(directory.FullName, "docs", "events", "schemas");
            }
        }

        throw new InvalidOperationException("The repository root (EnterpriseCommerce.sln) was not found.");
    });

    public static string FolderOf(string eventType) => Handled.Single(entry => entry.EventType == eventType).Folder;

    public static string ReadSample(string eventType) =>
        File.ReadAllText(Path.Combine(SchemaRoot.Value, FolderOf(eventType), "samples", $"{eventType}.v1.json"));

    public static bool PayloadAccepted(string eventType, JsonElement payload)
    {
        var schema = ValidatorSchema.FromFile(
            Path.Combine(SchemaRoot.Value, FolderOf(eventType), $"{eventType}.v1.schema.json"),
            new ValidatorSchema.Options(alwaysAssertFormat: true));
        return schema.Validate(payload, ValidationLevel.Flag).IsValid;
    }
}

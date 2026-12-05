using System.Text.Json;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Infrastructure.ServiceClients;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Infrastructure;

/// <summary>
/// The strict parsing of Order's fulfillment snapshot (ADR-038 sections 1 and 3): the documented shape maps, and
/// anything else becomes a snapshot that fails validation, so the intake is rejected and never half-trusted.
/// </summary>
public sealed class OrderSnapshotParsingTests
{
    private const string Documented = """
        {
          "orderId": "0193c0a0-0000-7000-8000-000000000001",
          "tenantId": "0193b6a0-11aa-7bbb-8ccc-0d0e0f101112",
          "orderNumber": "EC-0000000042",
          "customerSubject": "0193b6a1-aaaa-7bbb-8ccc-0d0e0f101113",
          "currency": "EUR",
          "confirmedAtUtc": "2026-12-05T10:00:03+00:00",
          "orderVersion": 5,
          "lines": [
            { "lineNumber": 1, "productId": "0193b6a2-2222-7333-8444-555566667777", "variantId": "0193b6a2-2222-7333-8444-555566668888",
              "sku": "BS-M", "name": "Blue shirt", "options": [ { "key": "size", "value": "M" } ], "quantity": 3 },
            { "lineNumber": 2, "productId": "0193b6a2-2222-7333-8444-555566669999", "variantId": "0193b6a2-2222-7333-8444-55556666aaaa",
              "sku": "SK-1", "name": "Socks", "options": [], "quantity": 1 }
          ]
        }
        """;

    [Fact]
    public void ADocumentedSnapshot_MapsEveryField_AndPassesTheDomainValidation()
    {
        var data = OrderSnapshotClient.Parse(Parse(Documented));

        Assert.Equal((Guid.Parse("0193c0a0-0000-7000-8000-000000000001"), Guid.Parse("0193b6a0-11aa-7bbb-8ccc-0d0e0f101112"), "EC-0000000042", "EUR"),
            (data.OrderId, data.TenantId, data.OrderNumber, data.Currency));
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 10, 0, 3, TimeSpan.Zero), data.ConfirmedAt);
        Assert.Equal([1, 2], data.Lines!.Select(line => line.LineNumber));
        Assert.Equal([new LineOption("size", "M")], data.Lines![0].Options);
        Assert.NotNull(OrderSnapshot.TryCreate(data.OrderId, data.TenantId, data.OrderNumber, data.CustomerSubject, data.Currency, data.ConfirmedAt, data.Lines, out var problem));
        Assert.Null(problem);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("\"snapshot\"")]
    public void ABodyThatIsNotTheDocumentedObject_IsAnInvalidSnapshot(string json) => AssertInvalid(json);

    [Theory]
    [InlineData("orderId", "\"not-a-guid\"")]
    [InlineData("tenantId", "123")]
    [InlineData("orderNumber", "null")]
    [InlineData("customerSubject", "5")]
    [InlineData("currency", "[]")]
    [InlineData("confirmedAtUtc", "\"yesterday\"")]
    [InlineData("confirmedAtUtc", "17")]
    [InlineData("lines", "null")]
    [InlineData("lines", "{}")]
    [InlineData("lines", "[{\"lineNumber\":\"1\"}]")]
    [InlineData("lines", "[1]")]
    public void AValueOfTheWrongShape_MakesTheWholeSnapshotInvalid(string property, string value)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(Documented)!.AsObject();
        node[property] = System.Text.Json.Nodes.JsonNode.Parse(value);

        AssertInvalid(node.ToJsonString());
    }

    [Fact]
    public void ALineWithAnOptionOfTheWrongShape_MakesTheWholeSnapshotInvalid()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(Documented)!.AsObject();
        node["lines"]![0]!["options"] = System.Text.Json.Nodes.JsonNode.Parse("[{\"key\":1,\"value\":\"M\"}]");

        AssertInvalid(node.ToJsonString());
    }

    [Fact]
    public void AMissingCustomerSubject_IsParsedAsNone_AndRefusedByTheDomain()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(Documented)!.AsObject();
        node["customerSubject"] = string.Empty;
        var data = OrderSnapshotClient.Parse(Parse(node.ToJsonString()));

        Assert.Null(OrderSnapshot.TryCreate(data.OrderId, data.TenantId, data.OrderNumber, data.CustomerSubject, data.Currency, data.ConfirmedAt, data.Lines, out var problem));
        Assert.Equal("invalid_customer_subject", problem);
    }

    private static void AssertInvalid(string json)
    {
        var data = OrderSnapshotClient.Parse(Parse(json));

        Assert.Null(OrderSnapshot.TryCreate(data.OrderId, data.TenantId, data.OrderNumber, data.CustomerSubject, data.Currency, data.ConfirmedAt, data.Lines, out var problem));
        Assert.NotNull(problem);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}

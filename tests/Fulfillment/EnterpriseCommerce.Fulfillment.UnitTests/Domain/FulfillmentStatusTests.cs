using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Domain;

public sealed class FulfillmentStatusTests
{
    [Fact]
    public void TheStatusNames_AreTheStoredAndPublishedContract()
    {
        // The names are written to CHECK constraints, history rows and integration events (ADR-037 section 3,
        // ADR-039 section 1): a rename is a breaking change, so the exact list is pinned.
        Assert.Equal(
            ["Pending", "Preparing", "Packed", "Shipped", "Delivered", "Cancelled"],
            Enum.GetNames<FulfillmentStatus>());
    }
}

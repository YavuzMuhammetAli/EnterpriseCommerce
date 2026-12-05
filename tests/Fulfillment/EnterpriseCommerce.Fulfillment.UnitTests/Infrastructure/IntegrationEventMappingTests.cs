using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Domain.Common;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.Infrastructure.Messaging;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Infrastructure;

public sealed class IntegrationEventMappingTests
{
    [Fact]
    public void EveryDomainEventOfTheService_HasAnIntegrationEventMapping()
    {
        var eventTypes = typeof(FulfillmentCreated).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IDomainEvent).IsAssignableFrom(type))
            .ToList();

        Assert.Equal(4, eventTypes.Count);
        var fulfillment = TestData.At(FulfillmentStatus.Packed, withShipment: true);
        fulfillment.Dispatch(TestData.Merchant, "c", TestData.T0.AddHours(1));
        fulfillment.ConfirmDelivery(TestData.Merchant, "c", TestData.T0.AddHours(2));
        var cancelled = TestData.Pending();
        cancelled.ApplyClosure("OrderCancelled", "c", TestData.T0.AddHours(1));
        var events = fulfillment.DomainEvents.Concat(cancelled.DomainEvents).ToList();

        Assert.Equal(eventTypes.Select(type => type.Name).Order(), events.Select(e => e.GetType().Name).Distinct().Order());
        Assert.All(events, domainEvent =>
        {
            var rows = FulfillmentIntegrationEvents.ToOutboxMessages(domainEvent, new MessageMetadata("c", "c"), "fulfillment.events");
            var row = Assert.Single(rows);
            Assert.Equal("fulfillment.events", row.Topic);
        });
    }

    [Fact]
    public void AnUnknownDomainEvent_IsNeverSilentlyDropped() =>
        Assert.Throws<InvalidOperationException>(() => FulfillmentIntegrationEvents.ToFact(new Unmapped(TestData.T0)));

    [Fact]
    public void TheKeyIsTheTenant_AndTheAggregateIsTheFulfillment()
    {
        var fulfillment = TestData.Pending();

        var row = Assert.Single(FulfillmentIntegrationEvents.ToOutboxMessages(fulfillment.DomainEvents[0], new MessageMetadata("c", "c"), "fulfillment.events"));

        Assert.Equal(TestData.TenantId.ToString(), row.MessageKey);
        Assert.Contains(fulfillment.Id.ToString(), row.Envelope, StringComparison.Ordinal);
        Assert.DoesNotContain(TestData.Customer, row.Envelope, StringComparison.Ordinal);
    }

    private sealed record Unmapped(DateTimeOffset OccurredAt) : IDomainEvent;
}

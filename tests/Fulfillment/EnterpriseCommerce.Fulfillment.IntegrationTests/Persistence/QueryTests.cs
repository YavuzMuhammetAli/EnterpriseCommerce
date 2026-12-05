using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Persistence;

/// <summary>The read side on a real SQL Server: tenant isolation, ordering, paging and the customer's ownership.</summary>
public sealed class QueryTests(SqlServerTestDatabase database) : IClassFixture<SqlServerTestDatabase>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PageRequest Page(int? page = null, int? size = null)
    {
        Assert.True(PageRequest.TryCreate(page, size, out var request, out _));
        return request;
    }

    [Fact]
    public async Task TheList_IsScopedToTheTenant_OldestFirst_Filtered_AndPaged()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var tenant = Guid.NewGuid();
        var first = await harness.SeedAtAsync(FulfillmentStatus.Pending, tenantId: tenant);
        var second = await harness.SeedAtAsync(FulfillmentStatus.Packed, tenantId: tenant);
        var third = await harness.SeedAtAsync(FulfillmentStatus.Shipped, tenantId: tenant);
        await harness.SeedAtAsync(FulfillmentStatus.Pending, tenantId: Guid.NewGuid());

        var all = await harness.QueryAsync((queries, _) => queries.ListAsync(tenant, null, null, Page(), Token));
        var paged = await harness.QueryAsync((queries, _) => queries.ListAsync(tenant, null, null, Page(2, 2), Token));
        var packed = await harness.QueryAsync((queries, _) => queries.ListAsync(tenant, FulfillmentStatus.Packed, null, Page(), Token));
        var byOrder = await harness.QueryAsync((queries, _) => queries.ListAsync(tenant, null, third.OrderId, Page(), Token));

        Assert.Equal(3, all.TotalCount);
        Assert.Equal([first.Id, second.Id, third.Id], all.Items.Select(item => item.Id));
        Assert.Equal([third.Id], paged.Items.Select(item => item.Id));
        Assert.Equal(3, paged.TotalCount);
        Assert.Equal([second.Id], packed.Items.Select(item => item.Id));
        Assert.Equal([third.Id], byOrder.Items.Select(item => item.Id));
        var shipped = all.Items[2];
        Assert.Equal(("Shipped", 2, "Example Post", "EX123456789"), (shipped.Status, shipped.LineCount, shipped.CarrierName, shipped.TrackingReference));
        Assert.Null(all.Items[0].CarrierName);
    }

    [Fact]
    public async Task AnotherTenantsFulfillment_IsInvisibleInTheListTheDetailAndTheHistory()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var ofA = await harness.SeedAtAsync(FulfillmentStatus.Packed, tenantId: tenantA);

        var list = await harness.QueryAsync((queries, _) => queries.ListAsync(tenantB, null, null, Page(), Token));
        var detail = await harness.QueryAsync((queries, _) => queries.FindAsync(tenantB, ofA.Id, Token));
        var history = await harness.QueryAsync((queries, _) => queries.HistoryAsync(tenantB, ofA.Id, Page(), Token));
        var ownDetail = await harness.QueryAsync((queries, _) => queries.FindAsync(tenantA, ofA.Id, Token));
        var ownHistory = await harness.QueryAsync((queries, _) => queries.HistoryAsync(tenantA, ofA.Id, Page(), Token));

        Assert.Empty(list.Items);
        Assert.Equal(0, list.TotalCount);
        Assert.Null(detail);
        Assert.Null(history);
        Assert.NotNull(ownDetail);
        Assert.Equal(["Create", "StartPreparation", "MarkPacked", "RegisterShipment"], ownHistory!.Items.Select(t => t.Action.ToString()));
        Assert.Equal(2, ownDetail.Lines.Count);
    }

    [Fact]
    public async Task TheHistory_IsPagedOldestFirst()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var f = await harness.SeedAtAsync(FulfillmentStatus.Shipped);

        var first = await harness.QueryAsync((queries, _) => queries.HistoryAsync(f.TenantId, f.Id, Page(1, 2), Token));
        var second = await harness.QueryAsync((queries, _) => queries.HistoryAsync(f.TenantId, f.Id, Page(2, 2), Token));

        Assert.Equal(5, first!.TotalCount);
        Assert.Equal(["Create", "StartPreparation"], first.Items.Select(t => t.Action.ToString()));
        Assert.Equal(["MarkPacked", "RegisterShipment"], second!.Items.Select(t => t.Action.ToString()));
    }

    [Fact]
    public async Task TheCustomerRead_NeedsTheOwnersSubject_AndShowsNothingToAnyoneElse()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var f = await harness.SeedAtAsync(FulfillmentStatus.Shipped);

        var owner = await harness.QueryAsync((_, service) => service.GetForCustomerAsync(new CustomerCaller(Seed.Customer), f.OrderId, Token));
        var other = await harness.QueryAsync((_, service) => service.GetForCustomerAsync(new CustomerCaller("someone-else"), f.OrderId, Token));
        var unknown = await harness.QueryAsync((_, service) => service.GetForCustomerAsync(new CustomerCaller(Seed.Customer), Guid.NewGuid(), Token));

        Assert.Equal(CommandStatus.Ok, owner.Status);
        Assert.Equal("Shipped", owner.Value!.Status);
        Assert.Equal(["Pending", "Preparing", "Packed", "Shipped"], owner.Value.History.Select(item => item.Status));
        Assert.Equal("Dispatched", owner.Value.Shipment!.Status);
        Assert.Equal(CommandStatus.NotFound, other.Status);
        Assert.Equal(CommandStatus.NotFound, unknown.Status);
    }

    [Fact]
    public async Task TheMerchantView_FromTheDatabase_CarriesNoCustomerSubject()
    {
        database.RequireAvailable();
        await using var harness = new PersistenceHarness(database.ConnectionString);
        var f = await harness.SeedAtAsync(FulfillmentStatus.Packed);

        var result = await harness.QueryAsync((_, service) => service.GetAsync(harness.Caller, f.TenantId, f.Id, Token));

        Assert.Equal(CommandStatus.Ok, result.Status);
        Assert.DoesNotContain(Seed.Customer, System.Text.Json.JsonSerializer.Serialize(result.Value), StringComparison.Ordinal);
    }
}

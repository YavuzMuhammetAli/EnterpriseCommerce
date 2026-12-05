using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.Fulfillment.Application.Common;
using EnterpriseCommerce.Fulfillment.Application.Fulfillments;
using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Application;

public sealed class FulfillmentQueryTests
{
    private readonly Harness _h = new();

    private static CustomerCaller Owner => new(TestData.Customer);

    // --- merchant reads --------------------------------------------------------------------------------------

    [Fact]
    public async Task TheMerchantView_CarriesTheLinesAndShipmentButNeverTheCustomerSubject()
    {
        var f = _h.Seed(FulfillmentStatus.Shipped);

        var result = await _h.Queries.GetAsync(_h.Caller, TestData.TenantId, f.Id, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Ok, result.Status);
        var view = result.Value!;
        Assert.Equal(f.Version, view.Version);
        Assert.Equal(2, view.LineCount);
        Assert.Equal("Fragile", view.Shipment!.Note);
        Assert.Equal("Manual", view.Shipment.ProviderKind);
        Assert.DoesNotContain(TestData.Customer, System.Text.Json.JsonSerializer.Serialize(view), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(typeof(MerchantFulfillmentView))]
    [InlineData(typeof(MerchantLineView))]
    [InlineData(typeof(MerchantShipmentView))]
    [InlineData(typeof(FulfillmentSummary))]
    [InlineData(typeof(HistoryItemView))]
    [InlineData(typeof(CustomerFulfillmentView))]
    [InlineData(typeof(CustomerLineView))]
    [InlineData(typeof(CustomerShipmentView))]
    [InlineData(typeof(CustomerHistoryItemView))]
    public void NoViewHasAPriceAnAmountAnAddressOrASubject(Type view)
    {
        var names = view.GetProperties().Select(property => property.Name);

        Assert.DoesNotContain(names, name => name.Contains("Price", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Amount", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Total", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Address", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Subject", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TheHistoryView_NeverCarriesTheActorsSubject()
    {
        var f = _h.Seed(FulfillmentStatus.Shipped);

        var result = await _h.Queries.HistoryAsync(_h.Caller, TestData.TenantId, f.Id, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Ok, result.Status);
        Assert.Equal(f.Transitions.Count, result.Value!.TotalCount);
        Assert.Equal("Create", result.Value.Items[0].Action);
        Assert.Equal("System", result.Value.Items[0].ActorType);
        Assert.DoesNotContain(TestData.MerchantSubject, System.Text.Json.JsonSerializer.Serialize(result.Value), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherTenantsFulfillment_IsNotFound()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);

        var get = await _h.Queries.GetAsync(_h.Caller, TestData.OtherTenantId, f.Id, TestContext.Current.CancellationToken);
        var history = await _h.Queries.HistoryAsync(_h.Caller, TestData.OtherTenantId, f.Id, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.NotFound, get.Status);
        Assert.Equal(CommandStatus.NotFound, history.Status);
    }

    [Fact]
    public async Task EveryMerchantRead_NeedsAnActiveMembership()
    {
        _h.Verifier.Verdict = MembershipVerdict.Inactive;
        var f = _h.Seed(FulfillmentStatus.Pending);

        Assert.Equal(CommandStatus.TenantNotVisible, (await _h.Queries.GetAsync(_h.Caller, TestData.TenantId, f.Id, TestContext.Current.CancellationToken)).Status);
        Assert.Equal(CommandStatus.TenantNotVisible, (await _h.Queries.ListAsync(_h.Caller, TestData.TenantId, null, null, null, null, TestContext.Current.CancellationToken)).Status);
        Assert.Equal(CommandStatus.TenantNotVisible, (await _h.Queries.HistoryAsync(_h.Caller, TestData.TenantId, f.Id, null, null, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task AnUnknownRole_CannotRead()
    {
        _h.Verifier.Verdict = new MembershipVerdict(true, "MerchantAuditor");
        var f = _h.Seed(FulfillmentStatus.Pending);

        Assert.Equal(CommandStatus.PermissionDenied, (await _h.Queries.GetAsync(_h.Caller, TestData.TenantId, f.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task TheList_IsScopedToTheTenant_FilteredAndPaged()
    {
        _h.Seed(FulfillmentStatus.Pending);
        var packed = _h.Seed(FulfillmentStatus.Packed);
        _h.Store.Add(TestData.Pending(tenantId: TestData.OtherTenantId, orderId: Guid.NewGuid()));

        var all = await _h.Queries.ListAsync(_h.Caller, TestData.TenantId, null, null, null, null, TestContext.Current.CancellationToken);
        var filtered = await _h.Queries.ListAsync(_h.Caller, TestData.TenantId, "Packed", null, 1, 1, TestContext.Current.CancellationToken);

        Assert.Equal(2, all.Value!.TotalCount);
        Assert.Equal(20, all.Value.PageSize);
        Assert.Equal(1, filtered.Value!.TotalCount);
        Assert.Equal(packed.Id, filtered.Value.Items.Single().Id);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("PENDING")]
    [InlineData("0")]
    [InlineData("Unknown")]
    [InlineData("")]
    public async Task AStatusFilter_IsAnExactStatusName(string status)
    {
        var result = await _h.Queries.ListAsync(_h.Caller, TestData.TenantId, status, null, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Invalid, result.Status);
        Assert.Contains("status", result.Errors!.Keys);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    [InlineData(-1, 20)]
    public async Task AnOutOfRangePage_IsInvalid(int page, int pageSize)
    {
        var result = await _h.Queries.ListAsync(_h.Caller, TestData.TenantId, null, null, page, pageSize, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Invalid, result.Status);
    }

    // --- the customer's view ---------------------------------------------------------------------------------

    [Fact]
    public async Task TheOwner_SeesTheirOrdersFulfillment()
    {
        var f = _h.Seed(FulfillmentStatus.Shipped);

        var result = await _h.Queries.GetForCustomerAsync(Owner, f.OrderId, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.Ok, result.Status);
        Assert.Equal("Shipped", result.Value!.Status);
        Assert.Equal(f.Version, result.Value.Version);
        Assert.Equal("EC-0000000042", result.Value.OrderNumber);
        Assert.Equal(2, result.Value.Lines.Count);
        Assert.Equal("Dispatched", result.Value.Shipment!.Status);
        Assert.Equal("EX123456789", result.Value.Shipment.TrackingReference);
    }

    [Fact]
    public async Task AnotherCustomer_AnUnknownOrderAndAnOrderWithoutAFulfillment_AllLookTheSame()
    {
        var f = _h.Seed(FulfillmentStatus.Pending);

        var other = await _h.Queries.GetForCustomerAsync(new CustomerCaller("someone-else"), f.OrderId, TestContext.Current.CancellationToken);
        var unknown = await _h.Queries.GetForCustomerAsync(Owner, Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.NotFound, other.Status);
        Assert.Equal(CommandStatus.NotFound, unknown.Status);
        Assert.Equal(other, unknown);
    }

    [Theory]
    [InlineData(TestData.Customer + " ")]
    [InlineData("0193B6A1-AAAA-7BBB-8CCC-0D0E0F101113")]
    [InlineData("")]
    public async Task TheOwnerComparison_IsExact(string subject)
    {
        var f = _h.Seed(FulfillmentStatus.Pending);

        var result = await _h.Queries.GetForCustomerAsync(new CustomerCaller(subject), f.OrderId, TestContext.Current.CancellationToken);

        Assert.Equal(CommandStatus.NotFound, result.Status);
    }

    [Fact]
    public async Task ARegisteredButUndispatchedShipment_IsAMerchantDraftTheCustomerNeverSees()
    {
        var f = _h.Seed(FulfillmentStatus.Packed, withShipment: true);

        var result = await _h.Queries.GetForCustomerAsync(Owner, f.OrderId, TestContext.Current.CancellationToken);

        Assert.Null(result.Value!.Shipment);
        Assert.DoesNotContain("Fragile", System.Text.Json.JsonSerializer.Serialize(result.Value), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCustomersHistory_ListsStatusChangesOnly_OldestFirst()
    {
        var f = _h.Seed(FulfillmentStatus.Shipped);
        f.UpdateTracking("LATER-1", TestData.Merchant, "c", TestData.T0.AddHours(9));
        f.ApplyClosure("OrderCancelled", "c", TestData.T0.AddHours(10));

        var result = await _h.Queries.GetForCustomerAsync(Owner, f.OrderId, TestContext.Current.CancellationToken);

        Assert.Equal(
            ["Pending", "Preparing", "Packed", "Shipped"],
            result.Value!.History.Select(item => item.Status));
        Assert.Equal(result.Value.History.OrderBy(item => item.At), result.Value.History);
    }

    [Fact]
    public async Task ACancelledOrder_ShowsCancelledToTheCustomer()
    {
        var f = _h.Seed(FulfillmentStatus.Cancelled);

        var result = await _h.Queries.GetForCustomerAsync(Owner, f.OrderId, TestContext.Current.CancellationToken);

        Assert.Equal("Cancelled", result.Value!.Status);
        Assert.Equal("Cancelled", result.Value.History[^1].Status);
        Assert.Null(result.Value.Shipment);
    }

    [Fact]
    public async Task TheCustomerView_LeaksNeitherMerchantNorIdentityData()
    {
        var f = _h.Seed(FulfillmentStatus.Delivered);
        f.ApplyClosure("OrderCancelled", "c", TestData.T0.AddHours(10));

        var json = System.Text.Json.JsonSerializer.Serialize((await _h.Queries.GetForCustomerAsync(Owner, f.OrderId, TestContext.Current.CancellationToken)).Value);

        Assert.DoesNotContain("Fragile", json, StringComparison.Ordinal);
        Assert.DoesNotContain(TestData.MerchantSubject, json, StringComparison.Ordinal);
        Assert.DoesNotContain(TestData.TenantId.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.Lines[0].ProductId.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(f.Lines[0].VariantId.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("intervention", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OrderCancelled", json, StringComparison.Ordinal);
    }
}

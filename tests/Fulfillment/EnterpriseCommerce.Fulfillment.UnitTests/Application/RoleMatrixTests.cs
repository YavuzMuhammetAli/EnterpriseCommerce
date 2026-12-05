using EnterpriseCommerce.Fulfillment.Application.Authorization;
using EnterpriseCommerce.Fulfillment.Application.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnterpriseCommerce.Fulfillment.UnitTests.Application;

public sealed class RoleMatrixTests
{
    private const FulfillmentPermission View = FulfillmentPermission.ViewFulfillments;
    private const FulfillmentPermission Process = FulfillmentPermission.ProcessFulfillments;
    private const FulfillmentPermission Confirm = FulfillmentPermission.ConfirmDelivery;

    [Theory]
    [InlineData("MerchantOwner", View, true)]
    [InlineData("MerchantOwner", Process, true)]
    [InlineData("MerchantOwner", Confirm, true)]
    [InlineData("MerchantAdmin", View, true)]
    [InlineData("MerchantAdmin", Process, true)]
    [InlineData("MerchantAdmin", Confirm, true)]
    [InlineData("MerchantStaff", View, true)]
    [InlineData("MerchantStaff", Process, true)]
    [InlineData("MerchantStaff", Confirm, false)]
    public void EveryKnownRole_HasTheDocumentedPermissions(string role, FulfillmentPermission permission, bool granted)
    {
        Assert.Equal(granted, FulfillmentRolePermissions.Grants(role, permission));
        Assert.True(FulfillmentRolePermissions.IsKnownRole(role));
    }

    [Theory]
    [InlineData("MerchantAuditor")]
    [InlineData("merchantowner")]
    [InlineData("MERCHANTOWNER")]
    [InlineData("Owner")]
    [InlineData(" MerchantOwner")]
    [InlineData("")]
    [InlineData(null)]
    public void AnUnknownRole_GrantsNothing(string? role)
    {
        Assert.False(FulfillmentRolePermissions.IsKnownRole(role));
        Assert.All(Enum.GetValues<FulfillmentPermission>(), permission => Assert.False(FulfillmentRolePermissions.Grants(role, permission)));
    }

    [Fact]
    public async Task AnInactiveMember_IsNotVisible_WhateverItsRole()
    {
        var verifier = new FakeMembershipVerifier { Verdict = new MembershipVerdict(false, "MerchantOwner") };
        var authorizer = new FulfillmentAccessAuthorizer(verifier, NullLogger<FulfillmentAccessAuthorizer>.Instance);

        var access = await authorizer.AuthorizeAsync(new MerchantCaller("u", "c"), TestData.TenantId, View, TestContext.Current.CancellationToken);

        Assert.Equal(FulfillmentAccess.NotVisible, access);
        Assert.Equal(CommandStatus.TenantNotVisible, FulfillmentAccessAuthorizer.StatusOf(access));
    }

    [Fact]
    public async Task AnActiveMemberWithoutThePermission_IsForbidden()
    {
        var verifier = new FakeMembershipVerifier { Verdict = new MembershipVerdict(true, "MerchantStaff") };
        var authorizer = new FulfillmentAccessAuthorizer(verifier, NullLogger<FulfillmentAccessAuthorizer>.Instance);

        var access = await authorizer.AuthorizeAsync(new MerchantCaller("u", "c"), TestData.TenantId, Confirm, TestContext.Current.CancellationToken);

        Assert.Equal(FulfillmentAccess.Forbidden, access);
        Assert.Equal(CommandStatus.PermissionDenied, FulfillmentAccessAuthorizer.StatusOf(access));
    }

    [Fact]
    public async Task AnActiveMemberWithAnUnknownRole_IsForbiddenEverywhere()
    {
        var verifier = new FakeMembershipVerifier { Verdict = new MembershipVerdict(true, "MerchantAuditor") };
        var authorizer = new FulfillmentAccessAuthorizer(verifier, NullLogger<FulfillmentAccessAuthorizer>.Instance);

        foreach (var permission in Enum.GetValues<FulfillmentPermission>())
        {
            Assert.Equal(FulfillmentAccess.Forbidden, await authorizer.AuthorizeAsync(new MerchantCaller("u", "c"), TestData.TenantId, permission, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task TheVerdict_IsAskedForEveryRequest_NeverCached()
    {
        var verifier = new FakeMembershipVerifier();
        var authorizer = new FulfillmentAccessAuthorizer(verifier, NullLogger<FulfillmentAccessAuthorizer>.Instance);
        var caller = new MerchantCaller("user-7", "corr-9");

        await authorizer.AuthorizeAsync(caller, TestData.TenantId, View, TestContext.Current.CancellationToken);
        await authorizer.AuthorizeAsync(caller, TestData.TenantId, View, TestContext.Current.CancellationToken);

        Assert.Equal(2, verifier.Requests.Count);
        Assert.Equal((TestData.TenantId, "user-7", "corr-9"), verifier.Requests[0]);
    }

    [Fact]
    public async Task NoVerdict_PropagatesAsUnavailable()
    {
        var verifier = new FakeMembershipVerifier { Unavailable = true };
        var authorizer = new FulfillmentAccessAuthorizer(verifier, NullLogger<FulfillmentAccessAuthorizer>.Instance);

        await Assert.ThrowsAsync<MembershipUnavailableException>(
            () => authorizer.AuthorizeAsync(new MerchantCaller("u", "c"), TestData.TenantId, View, TestContext.Current.CancellationToken));
    }
}

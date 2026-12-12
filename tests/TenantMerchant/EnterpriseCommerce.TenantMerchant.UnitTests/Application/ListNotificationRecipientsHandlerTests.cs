using EnterpriseCommerce.TenantMerchant.Application.Tenants;
using EnterpriseCommerce.TenantMerchant.Domain.Memberships;
using EnterpriseCommerce.TenantMerchant.Domain.Tenants;

namespace EnterpriseCommerce.TenantMerchant.UnitTests.Application;

/// <summary>The recipients of a tenant's merchant notifications (ADR-043 section 3): the rule, without a database.</summary>
public sealed class ListNotificationRecipientsHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryTenantStore _store = new();
    private readonly ListNotificationRecipientsHandler _handler;
    private readonly Tenant _acme;

    public ListNotificationRecipientsHandlerTests()
    {
        _handler = new ListNotificationRecipientsHandler(_store);
        _acme = AddTenant("acme", "owner-a");
    }

    [Fact]
    public async Task ActiveOwnersAndAdmins_AreListed_WithTheirRole_OldestFirst()
    {
        AddMember(_acme.Id, "admin-1", MerchantRole.MerchantAdmin);
        AddMember(_acme.Id, "admin-2", MerchantRole.MerchantAdmin);

        var recipients = await _handler.HandleAsync(_acme.Id, TestContext.Current.CancellationToken);

        Assert.Equal(
            [("owner-a", MerchantRole.MerchantOwner), ("admin-1", MerchantRole.MerchantAdmin), ("admin-2", MerchantRole.MerchantAdmin)],
            recipients!.Select(recipient => (recipient.SubjectId, recipient.Role)));
    }

    [Fact]
    public async Task StaffAndSuspendedAndRemovedMembers_AreNotListed()
    {
        AddMember(_acme.Id, "staff", MerchantRole.MerchantStaff);
        AddMember(_acme.Id, "suspended-admin", MerchantRole.MerchantAdmin).Suspend(activeOwnerCount: 1, Now);
        AddMember(_acme.Id, "removed-admin", MerchantRole.MerchantAdmin).Remove(activeOwnerCount: 1, Now);

        var recipients = await _handler.HandleAsync(_acme.Id, TestContext.Current.CancellationToken);

        Assert.Equal(["owner-a"], recipients!.Select(recipient => recipient.SubjectId));
    }

    [Fact]
    public async Task AnotherTenantsMembers_AreNeverListed()
    {
        var globex = AddTenant("globex", "owner-g");
        AddMember(globex.Id, "admin-g", MerchantRole.MerchantAdmin);

        var recipients = await _handler.HandleAsync(_acme.Id, TestContext.Current.CancellationToken);

        Assert.Equal(["owner-a"], recipients!.Select(recipient => recipient.SubjectId));
    }

    [Fact]
    public async Task AnUnknownTenant_AndATenantThatIsNotActive_AreTheSameAnswer()
    {
        var unknown = await _handler.HandleAsync(Guid.CreateVersion7(), TestContext.Current.CancellationToken);
        _store.TenantStatusOverride = (TenantStatus)99;
        var inactive = await _handler.HandleAsync(_acme.Id, TestContext.Current.CancellationToken);

        Assert.Null(unknown);
        Assert.Null(inactive);
    }

    private Tenant AddTenant(string slug, string owner)
    {
        TenantSlug.TryCreate(slug, out var tenantSlug);
        MerchantDisplayName.TryCreate(slug, out var name);
        ActorReference.TryCreate("admin", out var actor);
        SubjectId.TryCreate(owner, out var subject);
        var tenant = Tenant.Provision(tenantSlug!, name!, new ProvisioningRecord("svc-admin", slug, new byte[32], actor!), Now);
        _store.Tenants.Add(tenant);
        _store.Memberships.Add(Membership.CreateOwner(tenant.Id, subject!, Now));
        return tenant;
    }

    private Membership AddMember(Guid tenantId, string subject, MerchantRole role)
    {
        SubjectId.TryCreate(subject, out var subjectId);
        var membership = Membership.CreateMember(tenantId, subjectId!, role, Now.AddSeconds(_store.Memberships.Count));
        _store.Memberships.Add(membership);
        return membership;
    }
}

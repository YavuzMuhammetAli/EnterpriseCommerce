using EnterpriseCommerce.TenantMerchant.Domain.Tenants;

namespace EnterpriseCommerce.TenantMerchant.Application.Tenants;

/// <summary>
/// Who should be told about a tenant's merchant activity (ADR-043 section 3): the active <c>MerchantOwner</c> and
/// <c>MerchantAdmin</c> members of an <b>active</b> tenant. An unknown tenant and a tenant that is not active look the same
/// (<c>null</c>): a closed tenant receives nothing, and the answer does not say which case it is. No name, address or other
/// member data is returned, and the answer never says whether a given subject is a member.
/// </summary>
public sealed class ListNotificationRecipientsHandler(ITenantReadStore store)
{
    public async Task<IReadOnlyList<NotificationRecipientView>?> HandleAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var tenant = await store.GetTenantAsync(tenantId, cancellationToken);
        return tenant is { Status: TenantStatus.Active }
            ? await store.ListNotificationRecipientsAsync(tenantId, cancellationToken)
            : null;
    }
}

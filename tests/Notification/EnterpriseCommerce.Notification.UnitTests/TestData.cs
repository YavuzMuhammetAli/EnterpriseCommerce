using EnterpriseCommerce.Notification.Domain.Notifications;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.UnitTests;

/// <summary>A jitter source that always answers the same value: 0.5 is no jitter, 0 is minus 20 percent, 1 is plus 20 percent.</summary>
internal sealed class FixedJitter(double value = 0.5) : IJitterSource
{
    public double NextUnit() => value;
}

internal static class TestData
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    public static readonly Guid OrderId = Guid.Parse("0193c0a0-1111-7000-8000-000000000001");

    public static readonly Guid TenantId = Guid.Parse("0193c0a0-2222-7000-8000-000000000002");

    public static readonly Guid EventId = Guid.Parse("0193c0a0-3333-7000-8000-000000000003");

    public const string OrderNumber = "EC-0000000042";

    public const string Owner = "worker-a";

    public static readonly RetryPolicy Policy = RetryPolicy.Default;

    public static readonly IJitterSource NoJitter = new FixedJitter();

    public static NotificationOrigin Origin => new(EventId, "corr-1", EventId.ToString("D"));

    public static TemplateData Data(NotificationKind kind)
    {
        var values = new Dictionary<string, string?>();
        foreach (var spec in kind.Keys)
        {
            values[spec.Name] = spec.Format switch
            {
                TemplateValueFormat.OrderNumber => OrderNumber,
                TemplateValueFormat.Amount => "59.90",
                TemplateValueFormat.CurrencyCode => "EUR",
                TemplateValueFormat.CarrierName => "Parcel Express",
                _ => "TRACK-123",
            };
        }

        Assert.True(TemplateData.TryCreate(kind, values, out var data, out var error), error);
        return data;
    }

    /// <summary>A pending customer notification, due at <see cref="T0" />.</summary>
    public static NotificationAggregate Customer(NotificationKind? kind = null, DateTimeOffset? now = null)
    {
        kind ??= NotificationKind.OrderConfirmed;
        return NotificationAggregate.Create(
            Guid.CreateVersion7(),
            kind,
            IdempotencyKeys.Customer(kind, OrderId),
            Origin,
            TenantId,
            OrderId,
            null,
            Data(kind),
            "en",
            now ?? T0);
    }

    /// <summary>A pending merchant fan-out parent.</summary>
    public static NotificationAggregate MerchantParent(DateTimeOffset? now = null) =>
        NotificationAggregate.Create(
            Guid.CreateVersion7(),
            NotificationKind.MerchantOrderReceived,
            IdempotencyKeys.MerchantParent(OrderId),
            Origin,
            TenantId,
            OrderId,
            null,
            Data(NotificationKind.MerchantOrderReceived),
            "en",
            now ?? T0);

    /// <summary>A pending security email expiring at the purpose's cap.</summary>
    public static NotificationAggregate Security(SecurityEmailPurpose purpose = SecurityEmailPurpose.EmailConfirmation, DateTimeOffset? now = null, DateTimeOffset? expiresAt = null) =>
        NotificationAggregate.Create(
            Guid.CreateVersion7(),
            NotificationKind.ForPurpose(purpose),
            IdempotencyKeys.Security("svc-identity", Guid.CreateVersion7()),
            new NotificationOrigin(null, "corr-1", "corr-1"),
            null,
            null,
            null,
            TemplateData.Empty,
            "en",
            now ?? T0,
            expiresAt);

    /// <summary>Claims it on behalf of <see cref="Owner" />; the lease is long.</summary>
    public static NotificationAggregate Claimed(NotificationAggregate notification, DateTimeOffset? now = null)
    {
        var at = now ?? T0;
        Assert.Equal(ClaimResult.Claimed, notification.Claim(Owner, at.AddMinutes(2), at, Policy, NoJitter));
        return notification;
    }
}

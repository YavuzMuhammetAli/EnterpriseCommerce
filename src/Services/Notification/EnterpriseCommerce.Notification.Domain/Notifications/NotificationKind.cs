namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>The names of the template data keys (ADR-040 section 2).</summary>
public static class TemplateKeys
{
    public const string OrderNumber = "orderNumber";

    public const string Total = "total";

    public const string Currency = "currency";

    public const string CarrierName = "carrierName";

    public const string TrackingReference = "trackingReference";
}

/// <summary>The shape a template data value must have. Everything but the carrier name is a closed format, so no free text enters a notification.</summary>
public enum TemplateValueFormat
{
    /// <summary><c>EC-</c> followed by 10 digits.</summary>
    OrderNumber = 0,

    /// <summary>A decimal amount with at most 2 decimals.</summary>
    Amount = 1,

    /// <summary>Three upper-case letters.</summary>
    CurrencyCode = 2,

    /// <summary>Letters, digits and hyphens only.</summary>
    Reference = 3,

    /// <summary>The merchant-entered carrier name: printable text without control characters. The only free text.</summary>
    CarrierName = 4,
}

/// <summary>One allowed template data key of a kind.</summary>
public sealed record TemplateKeySpec(string Name, int MaxLength, bool IsRequired, TemplateValueFormat Format);

/// <summary>
/// An entry of the template catalog (ADR-040 section 9, PHASE_10 section 8): the key of a template and everything that
/// is fixed about it. A kind is data, so adding one is a small, reviewed change.
/// </summary>
public sealed class NotificationKind
{
    private static readonly TemplateKeySpec OrderNumberKey = new(TemplateKeys.OrderNumber, 13, true, TemplateValueFormat.OrderNumber);

    private static readonly TemplateKeySpec TotalKey = new(TemplateKeys.Total, 16, true, TemplateValueFormat.Amount);

    private static readonly TemplateKeySpec CurrencyKey = new(TemplateKeys.Currency, 3, true, TemplateValueFormat.CurrencyCode);

    private static readonly TemplateKeySpec CarrierKey = new(TemplateKeys.CarrierName, 100, true, TemplateValueFormat.CarrierName);

    private static readonly TemplateKeySpec TrackingKey = new(TemplateKeys.TrackingReference, 64, false, TemplateValueFormat.Reference);

    private NotificationKind(
        string key,
        NotificationCategory category,
        RecipientRole recipientRole,
        int templateVersion,
        bool isSecurityEmail,
        TimeSpan? securityMaxAge,
        params TemplateKeySpec[] keys)
    {
        Key = key;
        Category = category;
        RecipientRole = recipientRole;
        TemplateVersion = templateVersion;
        IsSecurityEmail = isSecurityEmail;
        SecurityMaxAge = securityMaxAge;
        Keys = keys;
    }

    /// <summary>The account-confirmation security email.</summary>
    public static NotificationKind AccountConfirmation { get; } = new(
        "account-confirmation", NotificationCategory.Security, RecipientRole.AccountHolder, 1, true, TimeSpan.FromHours(24));

    /// <summary>The password-reset security email. Identity's longest configurable reset lifetime is 1 hour.</summary>
    public static NotificationKind SecurityReset { get; } = new(
        "password-reset", NotificationCategory.Security, RecipientRole.AccountHolder, 1, true, TimeSpan.FromHours(1));

    /// <summary>The order confirmation, which also serves as the payment receipt.</summary>
    public static NotificationKind OrderConfirmed { get; } = new(
        "order-confirmed", NotificationCategory.OrderUpdates, RecipientRole.Customer, 1, false, null, OrderNumberKey, TotalKey, CurrencyKey);

    /// <summary>The merchant's new-order email. A row without a recipient is the fan-out parent; a row with one is a child.</summary>
    public static NotificationKind MerchantOrderReceived { get; } = new(
        "merchant-order-received", NotificationCategory.MerchantOrderActivity, RecipientRole.MerchantMember, 1, false, null, OrderNumberKey, TotalKey, CurrencyKey);

    public static NotificationKind OrderExpired { get; } = new(
        "order-expired", NotificationCategory.OrderUpdates, RecipientRole.Customer, 1, false, null, OrderNumberKey);

    public static NotificationKind PaymentDeclined { get; } = new(
        "payment-declined", NotificationCategory.OrderUpdates, RecipientRole.Customer, 1, false, null, OrderNumberKey);

    public static NotificationKind ShipmentDispatched { get; } = new(
        "shipment-dispatched", NotificationCategory.OrderUpdates, RecipientRole.Customer, 1, false, null, OrderNumberKey, CarrierKey, TrackingKey);

    /// <summary>The wording says the merchant reports the delivery: it is the merchant's claim.</summary>
    public static NotificationKind OrderDelivered { get; } = new(
        "order-delivered", NotificationCategory.OrderUpdates, RecipientRole.Customer, 1, false, null, OrderNumberKey);

    public static NotificationKind FulfillmentCancelled { get; } = new(
        "fulfillment-cancelled", NotificationCategory.OrderUpdates, RecipientRole.Customer, 1, false, null, OrderNumberKey);

    /// <summary>Every kind, in a stable order.</summary>
    public static IReadOnlyList<NotificationKind> All { get; } =
    [
        AccountConfirmation,
        SecurityReset,
        OrderConfirmed,
        MerchantOrderReceived,
        OrderExpired,
        PaymentDeclined,
        ShipmentDispatched,
        OrderDelivered,
        FulfillmentCancelled,
    ];

    /// <summary>The template key, for example <c>order-confirmed</c>.</summary>
    public string Key { get; }

    public NotificationCategory Category { get; }

    public RecipientRole RecipientRole { get; }

    /// <summary>The version of the template that ships with the service. Recorded on every notification.</summary>
    public int TemplateVersion { get; }

    /// <summary>A security email comes from Identity through the intake. Its recipient and link are encrypted content, never template data.</summary>
    public bool IsSecurityEmail { get; }

    /// <summary>The cap of a security email's maximum age, or <see langword="null" /> for the kinds with the 24-hour default.</summary>
    public TimeSpan? SecurityMaxAge { get; }

    /// <summary>The allowed template data keys, with their limits.</summary>
    public IReadOnlyList<TemplateKeySpec> Keys { get; }

    /// <summary>Whether the kind belongs to an order: it needs a tenant and an order ID.</summary>
    public bool IsOrderBased => !IsSecurityEmail;

    public static bool TryParse(string? key, out NotificationKind kind)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.Key, key, StringComparison.Ordinal))
            {
                kind = candidate;
                return true;
            }
        }

        kind = null!;
        return false;
    }

    /// <summary>The kind of a security email purpose.</summary>
    public static NotificationKind ForPurpose(SecurityEmailPurpose purpose) => purpose switch
    {
        SecurityEmailPurpose.EmailConfirmation => AccountConfirmation,
        SecurityEmailPurpose.Reset => SecurityReset,
        _ => throw new ArgumentOutOfRangeException(nameof(purpose)),
    };

    public override string ToString() => Key;
}

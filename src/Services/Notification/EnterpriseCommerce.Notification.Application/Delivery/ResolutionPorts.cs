namespace EnterpriseCommerce.Notification.Application.Delivery;

public enum ResolutionKind
{
    /// <summary>The answer is usable.</summary>
    Found = 0,

    /// <summary>The dependency says there is no such thing.</summary>
    NotFound = 1,

    /// <summary>The dependency could not answer: unreachable, <c>5xx</c>, a timeout, no service token (a deferral, not a failure).</summary>
    Unavailable = 2,
}

/// <summary>What Order tells Notification about an order (ADR-043 section 1). No lines, no prices per line.</summary>
public sealed record OrderNotificationContext(
    Guid OrderId,
    Guid TenantId,
    string OrderNumber,
    string CustomerSubject,
    string Status,
    string Currency,
    decimal Total,
    int LineCount);

public sealed record OrderContextAnswer(ResolutionKind Kind, OrderNotificationContext? Context)
{
    public static OrderContextAnswer Found(OrderNotificationContext context) => new(ResolutionKind.Found, context);

    public static OrderContextAnswer NotFound { get; } = new(ResolutionKind.NotFound, null);

    public static OrderContextAnswer Unavailable { get; } = new(ResolutionKind.Unavailable, null);
}

/// <summary>Order's notification context, over an authenticated internal call (ADR-043 section 1).</summary>
public interface IOrderNotificationContextClient
{
    Task<OrderContextAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken);
}

public enum AddressKind
{
    /// <summary>The account is active and its email confirmed: the address is given.</summary>
    Deliverable = 0,

    Unverified = 1,

    Inactive = 2,

    /// <summary>An unknown account.</summary>
    NotFound = 3,

    Unavailable = 4,
}

/// <summary>An address answer. It holds an address only when <see cref="Kind" /> is <see cref="AddressKind.Deliverable" />, and never prints it.</summary>
public sealed record AddressAnswer(AddressKind Kind, string? Email)
{
    public static AddressAnswer Deliverable(string email) => new(AddressKind.Deliverable, email);

    public static AddressAnswer Of(AddressKind kind) => new(kind, null);

    public override string ToString() => $"AddressAnswer {Kind}";
}

/// <summary>Identity's notification address, resolved at each attempt and never stored (ADR-043 section 2).</summary>
public interface IRecipientAddressResolver
{
    Task<AddressAnswer> ResolveAsync(string subject, string? correlationId, CancellationToken cancellationToken);
}

public enum MerchantRecipientRole
{
    Owner = 0,
    Admin = 1,
}

public sealed record MerchantRecipient(string SubjectId, MerchantRecipientRole Role);

public enum DirectoryKind
{
    Found = 0,

    /// <summary>The tenant is unknown or not active: a closed tenant receives nothing.</summary>
    TenantInactive = 1,

    Unavailable = 2,
}

public sealed record MerchantRecipientsAnswer(DirectoryKind Kind, IReadOnlyList<MerchantRecipient> Recipients)
{
    public static MerchantRecipientsAnswer Found(IReadOnlyList<MerchantRecipient> recipients) => new(DirectoryKind.Found, recipients);

    public static MerchantRecipientsAnswer TenantInactive { get; } = new(DirectoryKind.TenantInactive, []);

    public static MerchantRecipientsAnswer Unavailable { get; } = new(DirectoryKind.Unavailable, []);
}

/// <summary>The active Owners and Admins of an active tenant, from Tenant &amp; Merchant (ADR-043 section 3).</summary>
public interface IMerchantRecipientDirectory
{
    Task<MerchantRecipientsAnswer> GetAsync(Guid tenantId, string? correlationId, CancellationToken cancellationToken);
}

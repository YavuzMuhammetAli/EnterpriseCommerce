using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;

namespace EnterpriseCommerce.Order.Application.Checkout;

/// <summary>One line of the cart snapshot: Cart's indicative price, as the customer saw it.</summary>
/// <param name="IsAvailable">Whether Cart reports the line as <c>available</c>; an unknown value is not available.</param>
public sealed record CartSnapshotLine(Guid ItemId, Guid ProductId, Guid VariantId, int Quantity, decimal UnitPrice, string Currency, bool IsAvailable);

/// <summary>The customer's cart at the reviewed version (ADR-032 section 2).</summary>
public sealed record CartSnapshot(Guid CartId, int Version, Guid MerchantTenantId, string Currency, IReadOnlyList<CartSnapshotLine> Lines);

public enum CartSnapshotStatus
{
    Snapshot,

    /// <summary>The cart is at another version: it changed after the customer reviewed it.</summary>
    VersionMismatch,

    /// <summary>No cart, an expired cart, or a cart without lines.</summary>
    Empty,

    /// <summary>Cart gave no usable answer.</summary>
    Unavailable,
}

public sealed record CartSnapshotResult(CartSnapshotStatus Status, CartSnapshot? Snapshot = null, int CurrentVersion = 0);

/// <summary>
/// Cart's internal checkout hand-off (ADR-032), called with the <c>svc-order</c> service client. The customer is the
/// subject of the checkout request's own validated token, never a request value.
/// </summary>
public interface ICartCheckoutClient
{
    Task<CartSnapshotResult> GetSnapshotAsync(string customerSubject, int cartVersion, string correlationId, CancellationToken cancellationToken);

    /// <summary>The version-conditional clear; any answer of Cart (cleared, cart changed, no cart) is final.</summary>
    Task<CartCompletionOutcome> CompleteAsync(string customerSubject, Guid cartId, int cartVersion, string correlationId, CancellationToken cancellationToken);
}

/// <summary>An active variant of a published product, as Catalog answers now.</summary>
public sealed record CatalogVariant(Guid VariantId, string Sku, IReadOnlyList<VariantOption> Options, decimal Price, string Currency);

/// <summary>A published product, as Catalog's public read answers now: the authority for the order's prices.</summary>
public sealed record CatalogProduct(Guid ProductId, Guid TenantId, string Name, string? ImageUrl, string? ImageAltText, IReadOnlyDictionary<Guid, CatalogVariant> ActiveVariants);

/// <summary>Catalog's anonymous public product read (ADR-031 section 5).</summary>
public interface ICatalogProductReader
{
    /// <summary>The product as Catalog publishes it now, or <c>null</c> when it is not published (or unknown).</summary>
    /// <exception cref="CatalogUnavailableException">Catalog gave no usable answer.</exception>
    Task<CatalogProduct?> ReadAsync(Guid productId, string? correlationId, CancellationToken cancellationToken);
}

/// <summary>Catalog gave no usable answer: never turned into "not found", and the checkout writes nothing.</summary>
public sealed class CatalogUnavailableException : Exception
{
    public CatalogUnavailableException()
    {
    }

    public CatalogUnavailableException(string message)
        : base(message)
    {
    }

    public CatalogUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A line of the reservation request: one distinct variant and its quantity.</summary>
public sealed record ReservationRequestLine(Guid VariantId, int Quantity);

/// <summary>
/// Inventory's internal reservation API (INVENTORY_API_CONTRACT.md section 7), called with the <c>svc-order</c>
/// service client. Every call is idempotent: the create by its key and identical request, the release as a transition.
/// The client classifies every answer, so the saga never interprets a lost answer.
/// </summary>
public interface IInventoryReservationClient
{
    Task<ReservationOutcome> CreateAsync(
        Guid tenantId,
        string idempotencyKey,
        IReadOnlyList<ReservationRequestLine> lines,
        string reference,
        int expiresInSeconds,
        string correlationId,
        CancellationToken cancellationToken);

    Task<ReleaseOutcome> ReleaseAsync(Guid tenantId, Guid reservationId, string correlationId, CancellationToken cancellationToken);

    /// <summary>Commits the recorded reservation after a payment success (ADR-035 section 3): an idempotent transition.</summary>
    Task<CommitOutcome> CommitAsync(Guid tenantId, Guid reservationId, string correlationId, CancellationToken cancellationToken);
}

/// <summary>
/// What Order asks Payment to collect (PAYMENT_API_CONTRACT.md section 3, ADR-035 section 3): the order's own total,
/// its tenant and number, the payer, the deadline and the synthetic method, sent identically on every retry.
/// </summary>
public sealed record PaymentCreateRequest(
    Guid OrderId,
    Guid TenantId,
    string OrderNumber,
    string CustomerSubject,
    decimal Amount,
    string Currency,
    DateTimeOffset PayBy,
    string PaymentMethod,
    string IdempotencyKey,
    string CorrelationId);

/// <summary>
/// Payment's internal payment creation, called with the <c>svc-order</c> service client (scope
/// <c>svc.payment.payments</c>). Idempotent by its key and identical request; the client classifies every answer, so the
/// saga never interprets a lost answer.
/// </summary>
public interface IPaymentClient
{
    Task<PaymentCreateOutcome> CreateAsync(PaymentCreateRequest request, CancellationToken cancellationToken);
}

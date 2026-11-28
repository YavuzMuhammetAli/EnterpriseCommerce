namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>One line of Inventory's answer: the reserved variant, its inventory item and its quantity.</summary>
public sealed record ReservationLineRecord(Guid VariantId, Guid InventoryItemId, int Quantity);

/// <summary>What Inventory answered about the order's reservation (its representation or an event).</summary>
public sealed record ReservationRecord(
    Guid ReservationId,
    ReservationState Status,
    DateTimeOffset ExpiresAt,
    long Version,
    IReadOnlyList<ReservationLineRecord> Lines);

/// <summary>A reserved line as Order recorded it.</summary>
public sealed class OrderReservationLine
{
    private OrderReservationLine(Guid variantId, Guid inventoryItemId, int quantity)
    {
        VariantId = variantId;
        InventoryItemId = inventoryItemId;
        Quantity = quantity;
    }

    /// <summary>For the persistence layer only.</summary>
    private OrderReservationLine()
    {
    }

    public Guid VariantId { get; private set; }

    public Guid InventoryItemId { get; private set; }

    public int Quantity { get; private set; }

    internal static OrderReservationLine From(ReservationLineRecord line) => new(line.VariantId, line.InventoryItemId, line.Quantity);
}

/// <summary>
/// The order's single Inventory reservation (ADR-031 section 6): the persisted request, sent identically on every
/// attempt, and what Inventory answered. Inventory owns the reservation; this is Order's record of it.
/// </summary>
/// <remarks>
/// The request is fixed when the order is placed: the deterministic key and reference <c>order-{orderId}</c>, the lines
/// (the order's distinct variants and quantities) and the lifetime. The reservation ID is recorded once, from the first
/// answer, and never replaced.
/// </remarks>
public sealed class OrderReservation
{
    public const string KeyPrefix = "order-";

    private readonly List<OrderReservationLine> _lines = [];

    private OrderReservation(Guid orderId, int expiresInSeconds, DateTimeOffset now)
    {
        OrderId = orderId;
        IdempotencyKey = KeyFor(orderId);
        Reference = IdempotencyKey;
        ExpiresInSeconds = expiresInSeconds;
        Status = ReservationState.Unknown;
        UpdatedAt = now;
    }

    /// <summary>For the persistence layer only.</summary>
    private OrderReservation()
    {
        IdempotencyKey = string.Empty;
        Reference = string.Empty;
    }

    public Guid OrderId { get; private set; }

    /// <summary>The <c>Idempotency-Key</c> of every create request: <c>order-{orderId}</c>.</summary>
    public string IdempotencyKey { get; private set; }

    /// <summary>The reservation's <c>reference</c>, the same value: it lets a <c>ReservationExpired</c> find the order.</summary>
    public string Reference { get; private set; }

    /// <summary>The requested lifetime: the payment window, sent on every attempt.</summary>
    public int ExpiresInSeconds { get; private set; }

    /// <summary>Inventory's reservation ID, once an answer was recorded.</summary>
    public Guid? ReservationId { get; private set; }

    public ReservationState Status { get; private set; }

    /// <summary>Inventory's expiry, in Inventory's database time.</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    /// <summary>Inventory's reservation version, as last recorded.</summary>
    public long? InventoryVersion { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public IReadOnlyList<OrderReservationLine> Lines => _lines;

    public static string KeyFor(Guid orderId) => KeyPrefix + orderId.ToString("D");

    /// <summary>The order ID a reference names, or <c>null</c> when it is not an order reference.</summary>
    public static Guid? OrderIdOf(string? reference) =>
        reference is { Length: > 6 } && reference.StartsWith(KeyPrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(reference.AsSpan(KeyPrefix.Length), "D", out var orderId)
            ? orderId
            : null;

    internal static OrderReservation Request(Guid orderId, int expiresInSeconds, DateTimeOffset now) => new(orderId, expiresInSeconds, now);

    /// <summary>
    /// Records Inventory's answer. The first answer fixes the reservation ID and lines; a later answer may only advance
    /// the status of the same reservation. An answer naming another reservation, or lines other than requested, is
    /// refused (a defect).
    /// </summary>
    internal bool TryRecord(ReservationRecord record, IReadOnlyList<OrderLine> orderLines, DateTimeOffset now)
    {
        if (ReservationId is { } known)
        {
            if (known != record.ReservationId)
            {
                return false;
            }

            Advance(record.Status, record.Version, now);
            return true;
        }

        var requested = orderLines.Select(line => (line.VariantId, line.Quantity)).Order().ToList();
        var answered = record.Lines.Select(line => (line.VariantId, line.Quantity)).Order().ToList();
        if (!requested.SequenceEqual(answered))
        {
            return false;
        }

        ReservationId = record.ReservationId;
        Status = record.Status;
        ExpiresAt = record.ExpiresAt;
        InventoryVersion = record.Version;
        _lines.AddRange(record.Lines.Select(OrderReservationLine.From));
        UpdatedAt = now;
        return true;
    }

    /// <summary>Records a later status of the recorded reservation; a terminal status never goes back to active.</summary>
    internal void Advance(ReservationState status, long? version, DateTimeOffset now)
    {
        if (Status is ReservationState.Released or ReservationState.Expired or ReservationState.Committed || status == ReservationState.Unknown)
        {
            return;
        }

        Status = status;
        InventoryVersion = version ?? InventoryVersion;
        UpdatedAt = now;
    }
}

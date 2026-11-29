using EnterpriseCommerce.Order.Domain.Common;

namespace EnterpriseCommerce.Order.Domain.Orders;

/// <summary>What a checkout places: the validated cart snapshot priced by Catalog, and its idempotency.</summary>
/// <param name="OrderId">A new version 7 ID.</param>
/// <param name="OrderNumber">The unique number from the database sequence.</param>
/// <param name="CustomerSubject">The token's subject: the owner, for the order's lifetime.</param>
/// <param name="MerchantTenantId">The cart's single merchant, confirmed by Catalog for every line.</param>
/// <param name="Currency">The cart's single currency, confirmed by Catalog for every line.</param>
/// <param name="CartId">The checked-out cart.</param>
/// <param name="CartVersion">The cart version the customer reviewed.</param>
/// <param name="IdempotencyKey">The customer's <c>Idempotency-Key</c>.</param>
/// <param name="RequestFingerprint">SHA-256 of the canonical request.</param>
/// <param name="CorrelationId">The checkout request's correlation ID, reused by the saga's later steps.</param>
/// <param name="Lines">The lines in cart order: Catalog's snapshot and the cart's quantity.</param>
/// <param name="ReservationLifetimeSeconds">The payment window requested from Inventory.</param>
public sealed record PlaceOrder(
    Guid OrderId,
    string OrderNumber,
    string CustomerSubject,
    Guid MerchantTenantId,
    string Currency,
    Guid CartId,
    int CartVersion,
    string IdempotencyKey,
    byte[] RequestFingerprint,
    string CorrelationId,
    IReadOnlyList<(ProductSnapshot Snapshot, int Quantity)> Lines,
    int ReservationLifetimeSeconds);

/// <summary>
/// A storefront customer's order (ADR-031): immutable line snapshots, exact totals computed here, one currency and one
/// merchant, and the status lifecycle of section 2. Terminal statuses never reopen.
/// </summary>
/// <remarks>
/// Every transition increments <see cref="Version"/> (the public entity tag and the events' <c>orderVersion</c>),
/// stamps <see cref="UpdatedAt"/> and appends to the history. A transition that does not apply changes nothing.
/// </remarks>
public sealed class CustomerOrder : IHasDomainEvents
{
    public const int MaxLines = 50;
    public const int MinQuantity = 1;
    public const int MaxQuantity = 99;
    public const int MaxCorrelationIdLength = 64;

    private readonly List<OrderLine> _lines = [];
    private readonly List<OrderStatusChange> _history = [];
    private readonly List<IDomainEvent> _domainEvents = [];

    private CustomerOrder(PlaceOrder command, DateTimeOffset now)
    {
        Id = command.OrderId;
        OrderNumber = command.OrderNumber;
        CustomerSubject = command.CustomerSubject;
        MerchantTenantId = command.MerchantTenantId;
        Currency = command.Currency;
        CartId = command.CartId;
        CartVersion = command.CartVersion;
        CartClaimActive = true;
        IdempotencyKey = command.IdempotencyKey;
        RequestFingerprint = [.. command.RequestFingerprint];
        CorrelationId = command.CorrelationId;
        Status = OrderStatus.Pending;
        CreatedAt = now;
        UpdatedAt = now;
        Version = 1;
        Reservation = OrderReservation.Request(command.OrderId, command.ReservationLifetimeSeconds, now);
    }

    /// <summary>For the persistence layer only.</summary>
    private CustomerOrder()
    {
        OrderNumber = string.Empty;
        CustomerSubject = string.Empty;
        Currency = string.Empty;
        IdempotencyKey = string.Empty;
        RequestFingerprint = [];
        CorrelationId = string.Empty;
        Reservation = null!;
    }

    public Guid Id { get; private set; }

    public string OrderNumber { get; private set; }

    /// <summary>The owner (ADR-031 section 9). Never changes.</summary>
    public string CustomerSubject { get; private set; }

    public Guid MerchantTenantId { get; private set; }

    public OrderStatus Status { get; private set; }

    public CheckoutFailureReason? FailureReason { get; private set; }

    public OrderClosedReason? ClosedReason { get; private set; }

    public string Currency { get; private set; }

    /// <summary>The sum of the line totals, exact.</summary>
    public decimal Subtotal { get; private set; }

    /// <summary>Equal to <see cref="Subtotal"/>: no tax, shipping or discount rule exists (ADR-031 section 4).</summary>
    public decimal Total { get; private set; }

    public int LineCount { get; private set; }

    public Guid CartId { get; private set; }

    public int CartVersion { get; private set; }

    /// <summary>
    /// Whether this order holds its cart version: a second checkout of the same cart version is refused while it does
    /// (a filtered unique index). A failed checkout gives the claim up.
    /// </summary>
    public bool CartClaimActive { get; private set; }

    public string IdempotencyKey { get; private set; }

    public byte[] RequestFingerprint { get; private set; }

    public string CorrelationId { get; private set; }

    /// <summary>Until when the stock is reserved, once the order awaits payment.</summary>
    public DateTimeOffset? PaymentDueAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset? ClosedAt { get; private set; }

    /// <summary>1 when placed, then increased by exactly one per transition.</summary>
    public int Version { get; private set; }

    public IReadOnlyList<OrderLine> Lines => _lines;

    public IReadOnlyList<OrderStatusChange> History => _history;

    public OrderReservation Reservation { get; private set; }

    /// <summary>The customer's payment request, once there is one (ADR-035 section 2).</summary>
    public OrderPaymentRequest? Payment { get; private set; }

    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents;

    public bool IsTerminal => Status is OrderStatus.CheckoutFailed or OrderStatus.Cancelled or OrderStatus.Expired;

    public Money SubtotalMoney => new(Subtotal, Currency);

    public Money TotalMoney => new(Total, Currency);

    public void ClearDomainEvents() => _domainEvents.Clear();

    /// <summary>
    /// Places a <see cref="OrderStatus.Pending"/> order. The application validates every input before; the checks here
    /// are the backstop of the invariants, so an invalid order is never constructed.
    /// </summary>
    /// <exception cref="ArgumentException">An invariant is broken.</exception>
    public static CustomerOrder Place(PlaceOrder command, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(command);
        Require(command.OrderId != Guid.Empty, "An order needs an ID.");
        Require(command.OrderNumber is { Length: > 0 and <= OrderNumbers.Length }, "An order needs a number.");
        Require(Orders.CustomerSubject.IsValid(command.CustomerSubject), "An order needs a valid owner.");
        Require(command.MerchantTenantId != Guid.Empty, "An order needs its merchant.");
        Require(OrderMoney.IsSupportedCurrency(command.Currency), "An order needs a supported currency.");
        Require(command.CartId != Guid.Empty && command.CartVersion >= 1, "An order needs its cart and cart version.");
        Require(command.IdempotencyKey is { Length: > 0 and <= 100 }, "An order needs its idempotency key.");
        Require(command.RequestFingerprint is { Length: 32 }, "An order needs its request fingerprint.");
        Require(command.CorrelationId is { Length: > 0 and <= MaxCorrelationIdLength }, "An order needs its correlation ID.");
        Require(command.Lines is { Count: > 0 and <= MaxLines }, $"An order has 1 to {MaxLines} lines.");
        Require(command.Lines.Select(line => line.Snapshot.VariantId).Distinct().Count() == command.Lines.Count, "An order has one line per variant.");
        Require(command.Lines.All(line => line.Quantity is >= MinQuantity and <= MaxQuantity), $"A line has {MinQuantity} to {MaxQuantity} units.");
        Require(command.Lines.All(line => line.Snapshot.Currency == command.Currency), "Every line is priced in the order's currency.");
        Require(command.ReservationLifetimeSeconds > 0, "An order needs its reservation lifetime.");

        var order = new CustomerOrder(command, now);
        for (var index = 0; index < command.Lines.Count; index++)
        {
            var (snapshot, quantity) = command.Lines[index];
            order._lines.Add(OrderLine.Create(Guid.CreateVersion7(now), index + 1, snapshot, quantity));
        }

        order.LineCount = order._lines.Count;
        order.Subtotal = order._lines.Sum(line => line.LineTotal);
        order.Total = order.Subtotal;
        Require(order.Total <= OrderMoney.MaxTotal && OrderMoney.HasAtMostTwoDecimals(order.Total), "An order total is exact and bounded.");
        order._history.Add(OrderStatusChange.Record(order.Id, order.Version, OrderStatus.Pending, null, now));
        return order;
    }

    /// <summary>Records Inventory's answer about the reservation; <c>false</c> for an answer that contradicts the record.</summary>
    public bool RecordReservation(ReservationRecord record, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(record);
        return Reservation.TryRecord(record, _lines, now);
    }

    /// <summary>Records a later status of the recorded reservation (a release's answer, or an expiry).</summary>
    public void RecordReservationStatus(ReservationState status, long? version, DateTimeOffset now) => Reservation.Advance(status, version, now);

    /// <summary><see cref="OrderStatus.Pending"/> → <see cref="OrderStatus.AwaitingPayment"/>, once the reservation is active.</summary>
    /// <exception cref="InvalidOperationException">The order is not pending, or its reservation is not active.</exception>
    public void MarkAwaitingPayment(DateTimeOffset now)
    {
        if (Status != OrderStatus.Pending || Reservation.Status != ReservationState.Active || Reservation.ExpiresAt is not { } dueAt)
        {
            throw new InvalidOperationException("Only a pending order with an active reservation can await payment.");
        }

        PaymentDueAt = dueAt;
        Transition(OrderStatus.AwaitingPayment, null, now);
        _domainEvents.Add(new OrderAwaitingPayment(Id, MerchantTenantId, OrderNumber, Total, Currency, LineCount, dueAt, Version, now));
    }

    /// <summary>
    /// <see cref="OrderStatus.Pending"/> → <see cref="OrderStatus.CheckoutFailed"/>: the order gives its cart claim up.
    /// <c>false</c> when the order is not pending (nothing changes).
    /// </summary>
    public bool FailCheckout(CheckoutFailureReason reason, DateTimeOffset now)
    {
        if (Status != OrderStatus.Pending)
        {
            return false;
        }

        FailureReason = reason;
        CartClaimActive = false;
        ClosedAt = now;
        Transition(OrderStatus.CheckoutFailed, reason.ToString(), now);
        return true;
    }

    /// <summary>
    /// The customer's cancellation: only an order awaiting payment can be cancelled (ADR-031 section 8), also while its
    /// payment is in flight, but not once a payment success was accepted (ADR-035 section 7).
    /// </summary>
    public CancelOutcome Cancel(DateTimeOffset now)
    {
        if (Status == OrderStatus.Cancelled)
        {
            return CancelOutcome.AlreadyCancelled;
        }

        if (Status != OrderStatus.AwaitingPayment || Payment?.State == OrderPaymentState.Succeeded)
        {
            return CancelOutcome.NotCancellable;
        }

        Close(OrderStatus.Cancelled, OrderClosedReason.CustomerRequested, now);
        _domainEvents.Add(new OrderCancelled(Id, MerchantTenantId, OrderNumber, OrderClosedReason.CustomerRequested, Version, now));
        return CancelOutcome.Cancelled;
    }

    /// <summary>
    /// <see cref="OrderStatus.AwaitingPayment"/> → <see cref="OrderStatus.Expired"/>. <c>false</c> when the order does
    /// not await payment: a late expiry never changes a closed order.
    /// </summary>
    public bool Expire(OrderClosedReason reason, DateTimeOffset now)
    {
        if (Status != OrderStatus.AwaitingPayment)
        {
            return false;
        }

        Close(OrderStatus.Expired, reason, now);
        _domainEvents.Add(new OrderExpired(Id, MerchantTenantId, OrderNumber, reason, Version, now));
        return true;
    }

    /// <summary>
    /// The customer's payment request (ADR-035 section 2): one per order, before <c>payBy</c> (the payment deadline
    /// minus <paramref name="submissionMargin"/>). It is not a status change, but it increases <see cref="Version"/>, the
    /// entity tag, because the representation changes.
    /// </summary>
    public PaymentRequestOutcome RequestPayment(string paymentMethod, TimeSpan submissionMargin, DateTimeOffset now)
    {
        Require(OrderPaymentRequest.IsValidPaymentMethod(paymentMethod), "A payment method is a synthetic token.");

        // The order is the idempotency scope: a repeat answers the order in its current state, whatever it became since.
        if (Payment is { } existing)
        {
            return existing.PaymentMethod == paymentMethod ? PaymentRequestOutcome.AlreadyRequested : PaymentRequestOutcome.DifferentMethod;
        }

        if (Status != OrderStatus.AwaitingPayment || PaymentDueAt is not { } dueAt)
        {
            return PaymentRequestOutcome.NotPayable;
        }

        var payBy = dueAt - submissionMargin;
        if (now >= payBy)
        {
            return PaymentRequestOutcome.WindowElapsed;
        }

        Payment = OrderPaymentRequest.Create(Id, paymentMethod, payBy, now);
        Version++;
        UpdatedAt = now;
        return PaymentRequestOutcome.Requested;
    }

    /// <summary>Payment accepted the create; <c>false</c> when it names another payment than the one recorded.</summary>
    public bool RecordPaymentAccepted(Guid paymentId, DateTimeOffset now) =>
        Payment is { } payment && payment.RecordPayment(paymentId, now);

    /// <summary>
    /// A <c>PaymentSucceeded</c> for this order (ADR-035 section 4): accepted only while the order awaits payment, for
    /// the requested payment, and for exactly the order's total. The order is not confirmed yet: its reservation must be
    /// committed first.
    /// </summary>
    public bool AcceptPaymentSucceeded(Guid paymentId, decimal amount, string currency, DateTimeOffset now)
    {
        if (Status != OrderStatus.AwaitingPayment
            || Payment is not { State: OrderPaymentState.Requested or OrderPaymentState.Accepted } payment
            || amount != Total
            || !string.Equals(currency, Currency, StringComparison.Ordinal)
            || !payment.RecordPayment(paymentId, now))
        {
            return false;
        }

        payment.Succeed(now);
        UpdatedAt = now;
        return true;
    }

    /// <summary>
    /// A <c>PaymentFailed</c> for this order (ADR-035 section 4): a decline fails the checkout (<see cref="CheckoutFailureReason.PaymentDeclined"/>),
    /// any other reason expires the order. <c>false</c> when it does not apply, and nothing changes.
    /// </summary>
    public bool FailPayment(Guid paymentId, bool declined, DateTimeOffset now)
    {
        if (Status != OrderStatus.AwaitingPayment
            || Payment is not { State: OrderPaymentState.Requested or OrderPaymentState.Accepted } payment
            || !payment.RecordPayment(paymentId, now))
        {
            return false;
        }

        payment.Fail(now);
        if (!declined)
        {
            return Expire(OrderClosedReason.PaymentWindowElapsed, now);
        }

        FailureReason = CheckoutFailureReason.PaymentDeclined;
        CartClaimActive = false;
        ClosedAt = now;
        Transition(OrderStatus.CheckoutFailed, nameof(CheckoutFailureReason.PaymentDeclined), now);
        return true;
    }

    /// <summary>
    /// <see cref="OrderStatus.AwaitingPayment"/> → <see cref="OrderStatus.Confirmed"/> (ADR-013 rule 4, ADR-035 section 5):
    /// only with an accepted payment success and a committed reservation. <c>false</c> otherwise, and nothing changes.
    /// </summary>
    public bool Confirm(DateTimeOffset now)
    {
        if (Status != OrderStatus.AwaitingPayment
            || Payment is not { State: OrderPaymentState.Succeeded, PaymentId: { } paymentId }
            || Reservation.Status != ReservationState.Committed)
        {
            return false;
        }

        Transition(OrderStatus.Confirmed, null, now);
        _domainEvents.Add(new OrderConfirmed(Id, MerchantTenantId, OrderNumber, Total, Currency, paymentId, Version, now));
        return true;
    }

    private void Close(OrderStatus status, OrderClosedReason reason, DateTimeOffset now)
    {
        ClosedReason = reason;
        ClosedAt = now;
        Transition(status, reason.ToString(), now);
    }

    private void Transition(OrderStatus status, string? reason, DateTimeOffset now)
    {
        Status = status;
        Version++;
        UpdatedAt = now;
        _history.Add(OrderStatusChange.Record(Id, Version, status, reason, now));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new ArgumentException(message);
        }
    }
}

/// <summary>The order number format: <c>EC-</c> and 10 digits from a database sequence (unique, human-readable).</summary>
public static class OrderNumbers
{
    public const string Prefix = "EC-";
    public const int Digits = 10;
    public const int Length = 13;

    public static string Format(long sequenceValue) =>
        sequenceValue is > 0 and < 10_000_000_000
            ? Prefix + sequenceValue.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(sequenceValue), "The order number sequence is exhausted or invalid.");
}

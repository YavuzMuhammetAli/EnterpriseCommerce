using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Order.Infrastructure.Messaging;

/// <summary>Order's consumption of Payment's events (ADR-036 section 5): its second consumer.</summary>
internal static class OrderPaymentConsumer
{
    public const string ConsumerSection = "Order:PaymentConsumer";
    public const string GroupId = "order.payments";
    public const string MeterName = "EnterpriseCommerce.Order.PaymentConsumer";

    public static InboxConsumerProfile Profile { get; } = new()
    {
        ConsumerSection = ConsumerSection,
        KafkaSection = OrderOutbox.KafkaSection,
        DefaultTopic = "payment.events",
        DefaultGroupId = GroupId,
        KafkaClientId = "order-payment-consumer",
        MeterName = MeterName,
        SettingsReference = "ORDER_OPERATIONS.md section 2",
    };
}

/// <summary>
/// The shared part of Payment's v1 results (PAYMENT_EVENTS.md, ADR-035 section 4): the payload is validated by hand
/// against the committed schemas under <c>docs/events/schemas/payment</c> (a test checks the two agree); the order is
/// found by the payload's <c>orderId</c> within the envelope's tenant, locked with its saga, and the saga decides.
/// Foreign, unknown, other-tenant, mismatching and settled orders are no-ops that are still recorded.
/// </summary>
internal abstract partial class PaymentResultHandler(ILogger logger) : IIntegrationEventHandler<OrderDbContext>
{
    public string Producer => "payment";

    public abstract string EventType { get; }

    public IReadOnlySet<int> ImplementedVersions { get; } = new HashSet<int> { 1 };

    public int DefaultPreferredVersion => 1;

    public string? Validate(ReceivedEnvelope envelope, int version)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (version != 1)
        {
            return "payload-invalid:version";
        }

        if (envelope.TenantId is null)
        {
            return "envelope-invalid:tenantId-required";
        }

        var payload = envelope.Payload;
        if (!PayloadReader.TryGuid(payload, "orderId", out _))
        {
            return "payload-invalid:orderId";
        }

        if (!PayloadReader.TryString(payload, "orderNumber", out var number) || !OrderNumberPattern().IsMatch(number))
        {
            return "payload-invalid:orderNumber";
        }

        if (!PayloadReader.TryLong(payload, "paymentVersion", 1, out _))
        {
            return "payload-invalid:paymentVersion";
        }

        return ValidateSpecific(payload);
    }

    public async Task<string> ApplyAsync(OrderDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(fact);
        var envelope = fact.Envelope;
        PayloadReader.TryGuid(envelope.Payload, "orderId", out var orderId);
        var now = (await context.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0) AS [Value]").ToListAsync(cancellationToken)).Single();
        var session = new OrderWriteSession(context, now);
        if (await session.LockAsync(orderId, cancellationToken) is not { } locked)
        {
            return Recorded("unknown_order");
        }

        // ADR-014: a tenant ID is not proof; the event's effect stays within its tenant.
        if (locked.Order.MerchantTenantId != envelope.TenantId)
        {
            LogNotApplied(logger, EventType, envelope.EventId, "other_tenant");
            return Recorded("other_tenant");
        }

        // The consumed message causes any event this writes (ADR-033 section 1).
        context.UseMessageMetadata(new MessageMetadata(envelope.CorrelationId, envelope.EventId.ToString("D")));
        var effect = Apply(locked, envelope.AggregateId, envelope.Payload, now);
        if (effect is "mismatch")
        {
            LogNotApplied(logger, EventType, envelope.EventId, effect);
        }

        return Recorded(effect);
    }

    protected abstract string? ValidateSpecific(JsonElement payload);

    /// <summary>The saga's decision on the locked order; a bounded effect label.</summary>
    protected abstract string Apply(LockedOrder locked, Guid paymentId, JsonElement payload, DateTimeOffset now);

    protected static bool IsToken(string value) => TokenPattern().IsMatch(value);

    private string Recorded(string effect)
    {
        OrderMetrics.RecordPaymentResult(EventType, effect);
        return effect;
    }

    [GeneratedRegex("^EC-[0-9]{10}$", RegexOptions.CultureInvariant)]
    private static partial Regex OrderNumberPattern();

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    [LoggerMessage(EventId = 5165, Level = LogLevel.Warning, Message = "{EventType} {IntegrationEventId} was not applied ({Effect}): no order changes")]
    private static partial void LogNotApplied(ILogger logger, string eventType, Guid integrationEventId, string effect);
}

/// <summary>
/// Payment's <c>PaymentSucceeded</c> v1: for the order's requested payment and exactly its total, the saga commits the
/// reservation, then the order is confirmed. Anything else changes nothing; a late success is refunded by Payment.
/// </summary>
internal sealed partial class PaymentSucceededHandler(ILogger<PaymentSucceededHandler> logger) : PaymentResultHandler(logger)
{
    public override string EventType => "PaymentSucceeded";

    protected override string? ValidateSpecific(JsonElement payload)
    {
        if (!payload.TryGetProperty("amount", out var money)
            || money.ValueKind != JsonValueKind.Object
            || !money.TryGetProperty("amount", out var amount)
            || amount.ValueKind != JsonValueKind.Number
            || !amount.TryGetDecimal(out var value)
            || value <= 0
            || decimal.Round(value, 2) != value
            || !PayloadReader.TryString(money, "currency", out var currency)
            || !CurrencyPattern().IsMatch(currency))
        {
            return "payload-invalid:amount";
        }

        return PayloadReader.TryUtcTimestamp(payload, "succeededAtUtc", out _) ? null : "payload-invalid:succeededAtUtc";
    }

    protected override string Apply(LockedOrder locked, Guid paymentId, JsonElement payload, DateTimeOffset now)
    {
        var money = payload.GetProperty("amount");
        var amount = money.GetProperty("amount").GetDecimal();
        var currency = money.GetProperty("currency").GetString()!;
        if (locked.Saga.ApplyPaymentSucceeded(locked.Order, paymentId, amount, currency, now))
        {
            return "commit_started";
        }

        // A known payment for the open order whose amount or ID differs is a mismatch; anything else is a settled order.
        return locked.Order.Status == Domain.Orders.OrderStatus.AwaitingPayment && locked.Order.Payment is not null
            && (amount != locked.Order.Total || currency != locked.Order.Currency || (locked.Order.Payment.PaymentId is { } known && known != paymentId))
            ? "mismatch"
            : "no_op";
    }

    [GeneratedRegex("^[A-Z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPattern();
}

/// <summary>
/// Payment's <c>PaymentFailed</c> v1: a decline fails the checkout (<c>PaymentDeclined</c>), any other reason (an open
/// set, unknown values included) expires the order, and the saga releases the reservation.
/// </summary>
internal sealed partial class PaymentFailedHandler(ILogger<PaymentFailedHandler> logger) : PaymentResultHandler(logger)
{
    private readonly ILogger _logger = logger;

    public override string EventType => "PaymentFailed";

    protected override string? ValidateSpecific(JsonElement payload) =>
        PayloadReader.TryString(payload, "reason", out var reason) && IsToken(reason) ? null : "payload-invalid:reason";

    protected override string Apply(LockedOrder locked, Guid paymentId, JsonElement payload, DateTimeOffset now)
    {
        var reason = payload.GetProperty("reason").GetString()!;
        if (reason is not ("Declined" or "PaymentWindowElapsed" or "OrderClosed"))
        {
            // An unknown open-set value fails closed: the order is not paid, so it expires (PAYMENT_EVENTS.md).
            LogUnknownReason(_logger, reason);
        }

        var declined = reason == "Declined";
        if (locked.Saga.ApplyPaymentFailed(locked.Order, paymentId, declined, now))
        {
            return declined ? "checkout_failed" : "expired";
        }

        return locked.Order.Status == Domain.Orders.OrderStatus.AwaitingPayment && locked.Order.Payment?.PaymentId is { } known && known != paymentId
            ? "mismatch"
            : "no_op";
    }

    [LoggerMessage(EventId = 5166, Level = LogLevel.Warning, Message = "PaymentFailed carries the unknown reason {Reason}: the order is not paid and expires")]
    private static partial void LogUnknownReason(ILogger logger, string reason);
}

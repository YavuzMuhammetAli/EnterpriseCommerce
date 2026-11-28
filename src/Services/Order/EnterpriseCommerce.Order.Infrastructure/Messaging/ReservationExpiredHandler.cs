using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseCommerce.BuildingBlocks.Messaging.Consumption;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Domain.Orders;
using EnterpriseCommerce.Order.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Order.Infrastructure.Messaging;

/// <summary>Order's consumption of Inventory's events (ADR-033 section 6).</summary>
internal static class OrderConsumer
{
    public const string ConsumerSection = "Order:Consumer";
    public const string GroupId = "order.inventory-reservations";
    public const string MeterName = "EnterpriseCommerce.Order.Consumer";

    public static InboxConsumerProfile Profile { get; } = new()
    {
        ConsumerSection = ConsumerSection,
        KafkaSection = OrderOutbox.KafkaSection,
        DefaultTopic = "inventory.events",
        DefaultGroupId = GroupId,
        KafkaClientId = "order-inventory-consumer",
        MeterName = MeterName,
        SettingsReference = "ORDER_OPERATIONS.md section 2",
    };
}

/// <summary>
/// Applies Inventory's <c>ReservationExpired</c> v1 (INVENTORY_EVENTS.md, ADR-033 section 6) in the transaction of its
/// processed-event record: the order is found by the envelope's tenant and the payload's reference
/// (<c>order-{orderId}</c>), locked with its saga, and the saga decides. Foreign, unknown, other-tenant and settled orders
/// are no-ops that are still recorded. Kafka is never a prerequisite: the saga reconciles expiry by its own deadline.
/// </summary>
/// <remarks>
/// The payload is validated by hand against the committed schema <c>docs/events/schemas/inventory/ReservationExpired.v1.schema.json</c>
/// (a test checks the two agree). <c>status</c> is an open set and informational: the event type states the expiry, so
/// an unknown value is logged and counted but never changes the effect.
/// </remarks>
internal sealed partial class ReservationExpiredHandler(ILogger<ReservationExpiredHandler> logger) : IIntegrationEventHandler<OrderDbContext>
{
    public string Producer => "inventory";

    public string EventType => "ReservationExpired";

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
        if (!PayloadReader.TryString(payload, "status", out var status) || !TokenPattern().IsMatch(status))
        {
            return "payload-invalid:status";
        }

        if (!payload.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() is < 1 or > 50)
        {
            return "payload-invalid:lines";
        }

        foreach (var line in lines.EnumerateArray())
        {
            if (line.ValueKind != JsonValueKind.Object
                || !PayloadReader.TryGuid(line, "inventoryItemId", out _)
                || !PayloadReader.TryGuid(line, "productId", out _)
                || !PayloadReader.TryGuid(line, "variantId", out _)
                || !PayloadReader.TryInt(line, "quantity", 1, 1_000_000, out _))
            {
                return "payload-invalid:lines";
            }
        }

        if (!PayloadReader.TryUtcTimestamp(payload, "expiresAtUtc", out _))
        {
            return "payload-invalid:expiresAtUtc";
        }

        if (!payload.TryGetProperty("reference", out var reference)
            || reference.ValueKind is not (JsonValueKind.Null or JsonValueKind.String)
            || (reference.ValueKind == JsonValueKind.String && !ReferencePattern().IsMatch(reference.GetString()!)))
        {
            return "payload-invalid:reference";
        }

        return PayloadReader.TryLong(payload, "reservationVersion", 1, out _) ? null : "payload-invalid:reservationVersion";
    }

    public async Task<string> ApplyAsync(OrderDbContext context, ConsumedFact fact, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(fact);
        var envelope = fact.Envelope;
        var payload = envelope.Payload;
        PayloadReader.TryString(payload, "status", out var status);
        if (status != "Expired")
        {
            LogUnknownStatus(logger, envelope.EventId, status);
            OrderMetrics.RecordReservationExpired("unknown_status");
        }

        var reference = payload.GetProperty("reference").ValueKind == JsonValueKind.String ? payload.GetProperty("reference").GetString() : null;
        if (OrderReservation.OrderIdOf(reference) is not { } orderId)
        {
            return Recorded("foreign");
        }

        var now = (await context.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0) AS [Value]").ToListAsync(cancellationToken)).Single();
        var session = new OrderWriteSession(context, now);
        if (await session.LockAsync(orderId, cancellationToken) is not { } locked)
        {
            return Recorded("unknown_order");
        }

        // ADR-014: a tenant ID is not proof; the event's effect stays within its tenant.
        if (locked.Order.MerchantTenantId != envelope.TenantId)
        {
            LogOtherTenant(logger, envelope.EventId);
            return Recorded("other_tenant");
        }

        PayloadReader.TryUtcTimestamp(payload, "expiresAtUtc", out var expiresAt);
        PayloadReader.TryLong(payload, "reservationVersion", 1, out var version);
        var lines = payload.GetProperty("lines").EnumerateArray()
            .Select(line =>
            {
                PayloadReader.TryGuid(line, "variantId", out var variantId);
                PayloadReader.TryGuid(line, "inventoryItemId", out var itemId);
                PayloadReader.TryInt(line, "quantity", 1, 1_000_000, out var quantity);
                return new ReservationLineRecord(variantId, itemId, quantity);
            })
            .ToList();

        // The consumed message causes any event this writes (ADR-033 section 1).
        context.UseMessageMetadata(new MessageMetadata(envelope.CorrelationId, envelope.EventId.ToString("D")));
        var changed = locked.Saga.ApplyReservationExpired(locked.Order, new ReservationRecord(envelope.AggregateId, ReservationState.Expired, expiresAt, version, lines), now);
        return Recorded(changed ? "applied" : "no_op");
    }

    private static string Recorded(string effect)
    {
        OrderMetrics.RecordReservationExpired(effect);
        return effect;
    }

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    [GeneratedRegex("^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ReferencePattern();

    [LoggerMessage(EventId = 5160, Level = LogLevel.Warning, Message = "ReservationExpired {IntegrationEventId} carries the unknown status {Status}: the event type decides the effect")]
    private static partial void LogUnknownStatus(ILogger logger, Guid integrationEventId, string status);

    [LoggerMessage(EventId = 5161, Level = LogLevel.Warning, Message = "ReservationExpired {IntegrationEventId} names an order of another tenant: no effect")]
    private static partial void LogOtherTenant(ILogger logger, Guid integrationEventId);
}

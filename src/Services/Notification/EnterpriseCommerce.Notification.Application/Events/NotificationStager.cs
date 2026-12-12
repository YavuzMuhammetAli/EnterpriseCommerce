using System.Globalization;
using EnterpriseCommerce.Notification.Domain.Notifications;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.Application.Events;

/// <summary>The settings of the consumers' staging (ADR-044 sections 4 and 5).</summary>
public sealed class EventStagingSettings
{
    /// <summary>A fact older than this when it is applied is staged <c>Suppressed</c>, never sent (<c>Notification:Consumers:MaxFactAge</c>).</summary>
    public TimeSpan MaxFactAge { get; init; } = StaleFactRule.DefaultMaxFactAge;

    public string DefaultCulture { get; init; } = "en";
}

/// <summary>
/// The envelope members a stager needs (docs/events/README.md). The causation of a notification is the fact's own
/// <c>eventId</c> (ADR-044 section 6), so the envelope's causation is not carried.
/// </summary>
public sealed record FactEnvelope(Guid EventId, DateTimeOffset OccurredAt, Guid? TenantId, string? CorrelationId);

/// <summary>A parsed fact an event stager reads. The consumer parses and validates the message, then hands one of these over.</summary>
public abstract record NotificationFact(FactEnvelope Envelope, Guid OrderId, string OrderNumber);

/// <summary><c>OrderConfirmed</c>: <c>total</c> is the amount paid.</summary>
public sealed record OrderConfirmedFact(FactEnvelope Envelope, Guid OrderId, string OrderNumber, decimal TotalAmount, string Currency)
    : NotificationFact(Envelope, OrderId, OrderNumber);

/// <summary><c>OrderExpired</c> (the <c>reason</c> is not needed).</summary>
public sealed record OrderExpiredFact(FactEnvelope Envelope, Guid OrderId, string OrderNumber) : NotificationFact(Envelope, OrderId, OrderNumber);

/// <summary><c>PaymentFailed</c>: <c>Reason</c> is an open set.</summary>
public sealed record PaymentFailedFact(FactEnvelope Envelope, Guid OrderId, string OrderNumber, string? Reason) : NotificationFact(Envelope, OrderId, OrderNumber);

/// <summary><c>ShipmentDispatched</c>: the tracking reference is nullable.</summary>
public sealed record ShipmentDispatchedFact(FactEnvelope Envelope, Guid OrderId, string OrderNumber, string? CarrierName, string? TrackingReference)
    : NotificationFact(Envelope, OrderId, OrderNumber);

/// <summary><c>FulfillmentDelivered</c>: the merchant's claim.</summary>
public sealed record FulfillmentDeliveredFact(FactEnvelope Envelope, Guid OrderId, string OrderNumber) : NotificationFact(Envelope, OrderId, OrderNumber);

/// <summary><c>FulfillmentCancelled</c>: defensive, it cannot occur today.</summary>
public sealed record FulfillmentCancelledFact(FactEnvelope Envelope, Guid OrderId, string OrderNumber) : NotificationFact(Envelope, OrderId, OrderNumber);

public enum StagingKind
{
    /// <summary>One or more rows are to be staged (some may be <c>Suppressed</c>).</summary>
    Staged = 0,

    /// <summary>The fact is known and deliberately sends nothing (a <c>PaymentFailed</c> that <c>OrderExpired</c> covers). Acknowledged without a record.</summary>
    NotApplicable = 1,

    /// <summary>An open-set value this version does not know: Warning, a metric, and no email. Not retried, not dead-lettered (ADR-044 section 5).</summary>
    UnknownValue = 2,

    /// <summary>The fact breaks its schema (no tenant, a malformed order number, an unusable amount): the consumer dead-letters it.</summary>
    Invalid = 3,
}

/// <summary>What a stager decided. <see cref="Detail" /> names the property and never carries a value that could be personal.</summary>
public sealed record StagingResult(StagingKind Kind, IReadOnlyList<NotificationAggregate> Notifications, string? Detail = null)
{
    public static StagingResult Of(StagingKind kind, string? detail = null) => new(kind, [], detail);
}

/// <summary>
/// The pure part of a consumer's effect (ADR-044 sections 2 to 6): a parsed fact, the time and the settings give the rows to
/// stage. It reads no database and calls no service. Duplicate keys are the persistence port's concern: an insert of an
/// existing key is a no-op (<see cref="EventNotificationRecorder" />).
/// </summary>
public sealed class NotificationStager(EventStagingSettings settings, Func<Guid>? newId = null)
{
    private readonly Func<Guid> _newId = newId ?? Guid.CreateVersion7;

    /// <summary>
    /// <c>PaymentFailed</c> reasons that mean the customer's payment was declined. Every other known reason is covered by
    /// <c>OrderExpired</c> and sends nothing here.
    /// </summary>
    public const string DeclinedReason = "Declined";

    private static readonly string[] CoveredByOrderExpired = ["PaymentWindowElapsed", "OrderClosed"];

    public StagingResult Stage(NotificationFact fact, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(fact);

        if (fact.Envelope.TenantId is not { } tenantId || tenantId == Guid.Empty || fact.OrderId == Guid.Empty || fact.Envelope.EventId == Guid.Empty)
        {
            return StagingResult.Of(StagingKind.Invalid, "tenantId");
        }

        switch (fact)
        {
            case OrderConfirmedFact confirmed:
                if (!TryFormatAmount(confirmed.TotalAmount, out var total))
                {
                    return StagingResult.Of(StagingKind.Invalid, "total.amount");
                }

                var money = new Dictionary<string, string?>
                {
                    [TemplateKeys.OrderNumber] = confirmed.OrderNumber,
                    [TemplateKeys.Total] = total,
                    [TemplateKeys.Currency] = confirmed.Currency,
                };

                // The customer's email, and the merchant parent that the worker expands into one child per Owner and Admin.
                return Build(fact, tenantId, now, [NotificationKind.OrderConfirmed, NotificationKind.MerchantOrderReceived], money);

            case OrderExpiredFact:
                return Build(fact, tenantId, now, [NotificationKind.OrderExpired], OrderNumberOnly(fact));

            case PaymentFailedFact failed:
                if (failed.Reason is null)
                {
                    return StagingResult.Of(StagingKind.Invalid, "reason");
                }

                if (string.Equals(failed.Reason, DeclinedReason, StringComparison.Ordinal))
                {
                    return Build(fact, tenantId, now, [NotificationKind.PaymentDeclined], OrderNumberOnly(fact));
                }

                return CoveredByOrderExpired.Contains(failed.Reason, StringComparer.Ordinal)
                    ? StagingResult.Of(StagingKind.NotApplicable, "reason")
                    : StagingResult.Of(StagingKind.UnknownValue, "reason");

            case ShipmentDispatchedFact dispatched:
                return Build(
                    fact,
                    tenantId,
                    now,
                    [NotificationKind.ShipmentDispatched],
                    new Dictionary<string, string?>
                    {
                        [TemplateKeys.OrderNumber] = dispatched.OrderNumber,
                        [TemplateKeys.CarrierName] = dispatched.CarrierName,
                        [TemplateKeys.TrackingReference] = dispatched.TrackingReference,
                    });

            case FulfillmentDeliveredFact:
                return Build(fact, tenantId, now, [NotificationKind.OrderDelivered], OrderNumberOnly(fact));

            case FulfillmentCancelledFact:
                return Build(fact, tenantId, now, [NotificationKind.FulfillmentCancelled], OrderNumberOnly(fact));

            default:
                return StagingResult.Of(StagingKind.Invalid, "type");
        }
    }

    private static Dictionary<string, string?> OrderNumberOnly(NotificationFact fact) =>
        new() { [TemplateKeys.OrderNumber] = fact.OrderNumber };

    private StagingResult Build(NotificationFact fact, Guid tenantId, DateTimeOffset now, NotificationKind[] kinds, Dictionary<string, string?> values)
    {
        var stale = StaleFactRule.IsStale(fact.Envelope.OccurredAt, now, settings.MaxFactAge);
        var origin = new NotificationOrigin(fact.Envelope.EventId, fact.Envelope.CorrelationId, fact.Envelope.EventId.ToString("D"));
        var rows = new List<NotificationAggregate>(kinds.Length);

        foreach (var kind in kinds)
        {
            // Only the keys the kind allows: the confirmed fact carries the total for the merchant too, but a kind that does not list a key drops it here.
            var kindValues = values.Where(pair => kind.Keys.Any(spec => spec.Name == pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            if (!TemplateData.TryCreate(kind, kindValues, out var data, out var error))
            {
                return StagingResult.Of(StagingKind.Invalid, error);
            }

            var key = kind == NotificationKind.MerchantOrderReceived ? IdempotencyKeys.MerchantParent(fact.OrderId) : IdempotencyKeys.Customer(kind, fact.OrderId);
            rows.Add(stale
                ? NotificationAggregate.CreateSuppressed(_newId(), kind, key, origin, tenantId, fact.OrderId, null, data, settings.DefaultCulture, now, StaleFactRule.SuppressionCode)
                : NotificationAggregate.Create(_newId(), kind, key, origin, tenantId, fact.OrderId, null, data, settings.DefaultCulture, now));
        }

        return new StagingResult(StagingKind.Staged, rows);
    }

    private static bool TryFormatAmount(decimal amount, out string formatted)
    {
        formatted = string.Empty;
        if (amount < 0 || amount != decimal.Round(amount, 2))
        {
            return false;
        }

        formatted = amount.ToString("0.00", CultureInfo.InvariantCulture);
        return true;
    }
}

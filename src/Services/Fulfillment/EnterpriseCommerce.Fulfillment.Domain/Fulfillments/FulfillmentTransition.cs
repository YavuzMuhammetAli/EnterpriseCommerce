namespace EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

/// <summary>
/// One row of the append-only history (ADR-037 section 3): what changed, from which status to which, who did it and
/// when. The actor subject (a merchant user's <c>sub</c>) is stored here and never returned or published.
/// </summary>
public sealed class FulfillmentTransition
{
    public const int MaxDetailLength = 200;

    internal FulfillmentTransition(
        FulfillmentAction action,
        FulfillmentStatus? from,
        FulfillmentStatus to,
        Actor actor,
        string? correlationId,
        DateTimeOffset occurredAt,
        string? detail)
    {
        Action = action;
        FromStatus = from;
        ToStatus = to;
        ActorType = actor.Type;
        ActorSubject = actor.Subject;
        CorrelationId = correlationId;
        OccurredAt = occurredAt;
        Detail = detail is { Length: > MaxDetailLength } ? detail[..MaxDetailLength] : detail;
    }

    /// <summary>For the persistence layer only.</summary>
    private FulfillmentTransition()
    {
    }

    public FulfillmentAction Action { get; private set; }

    public FulfillmentStatus? FromStatus { get; private set; }

    public FulfillmentStatus ToStatus { get; private set; }

    public ActorType ActorType { get; private set; }

    public string? ActorSubject { get; private set; }

    public string? CorrelationId { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>A short, bounded text, for example the closing event's type.</summary>
    public string? Detail { get; private set; }
}

/// <summary>Who causes a change: a merchant user, with the token's subject, or the system.</summary>
public sealed record Actor(ActorType Type, string? Subject)
{
    public static readonly Actor System = new(ActorType.System, null);

    public static Actor Merchant(string subject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        return new Actor(ActorType.Merchant, subject);
    }
}

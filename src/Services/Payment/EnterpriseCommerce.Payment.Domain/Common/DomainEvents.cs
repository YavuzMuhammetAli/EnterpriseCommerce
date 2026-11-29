namespace EnterpriseCommerce.Payment.Domain.Common;

/// <summary>
/// A fact an aggregate records about itself, internal to Payment. It is never published as it is: the Infrastructure
/// maps the public ones to versioned integration event contracts when the aggregate is saved (ADR-023 section 5,
/// ADR-036). There is no dispatcher and no mediator.
/// </summary>
public interface IDomainEvent
{
    /// <summary>The business time of the fact.</summary>
    DateTimeOffset OccurredAt { get; }
}

/// <summary>An aggregate that records domain events until it is saved.</summary>
public interface IHasDomainEvents
{
    IReadOnlyList<IDomainEvent> DomainEvents { get; }

    void ClearDomainEvents();
}

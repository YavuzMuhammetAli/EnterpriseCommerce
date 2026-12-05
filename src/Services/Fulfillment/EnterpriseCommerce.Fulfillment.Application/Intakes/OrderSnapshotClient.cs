using EnterpriseCommerce.Fulfillment.Domain.Fulfillments;

namespace EnterpriseCommerce.Fulfillment.Application.Intakes;

/// <summary>What Order's fulfillment-snapshot endpoint answered (ADR-038 section 3).</summary>
public enum SnapshotAnswerKind
{
    /// <summary><c>200</c> with a snapshot.</summary>
    Found,

    /// <summary><c>404 order-not-found</c>: a contract violation, not a retry case.</summary>
    NotFound,

    /// <summary><c>409 order-not-confirmed</c>: a contract violation, not a retry case.</summary>
    NotConfirmed,

    /// <summary>No usable answer: Order unreachable, <c>5xx</c>, a timeout, no service token, <c>401</c> or <c>403</c>. Retried forever.</summary>
    Unavailable,
}

/// <summary>The snapshot as Order stated it, before validation. Nothing in it is trusted yet.</summary>
public sealed record OrderSnapshotData(
    Guid OrderId,
    Guid TenantId,
    string? OrderNumber,
    string? CustomerSubject,
    string? Currency,
    DateTimeOffset ConfirmedAt,
    IReadOnlyList<SnapshotLine>? Lines);

public sealed record SnapshotAnswer(SnapshotAnswerKind Kind, OrderSnapshotData? Snapshot = null);

/// <summary>
/// Order's internal fulfillment snapshot (ADR-038 section 1), called by the intake worker only, outside any transaction,
/// with Fulfillment's service token. It never throws for an HTTP failure: it answers <see cref="SnapshotAnswerKind.Unavailable"/>.
/// </summary>
public interface IOrderSnapshotClient
{
    Task<SnapshotAnswer> GetAsync(Guid orderId, string? correlationId, CancellationToken cancellationToken);
}

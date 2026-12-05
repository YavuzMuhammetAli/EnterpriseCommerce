namespace EnterpriseCommerce.Fulfillment.Application.Common;

/// <summary>The outcome of a Fulfillment use case; the API maps each to its status and problem (FULFILLMENT_API_CONTRACT.md section 8).</summary>
public enum CommandStatus
{
    /// <summary>Done: a read, a transition, or a repeat whose target already held.</summary>
    Ok,

    /// <summary>The request is malformed; see the errors (<c>400</c>).</summary>
    Invalid,

    /// <summary>No active membership of the caller in the tenant, or no such tenant (<c>404 tenant-not-found</c>).</summary>
    TenantNotVisible,

    /// <summary>An active member whose role lacks the permission (<c>403 permission-denied</c>).</summary>
    PermissionDenied,

    /// <summary>No such fulfillment of the tenant or the customer (<c>404 fulfillment-not-found</c>).</summary>
    NotFound,

    /// <summary>A write without <c>If-Match</c> (<c>428</c>).</summary>
    PreconditionRequired,

    /// <summary>The <c>If-Match</c> tag is malformed or not current, and the action is no repeat (<c>412</c>).</summary>
    PreconditionFailed,

    /// <summary>The status does not allow the action (<c>409 invalid-transition</c>); see <c>CurrentStatus</c> and <c>Action</c>.</summary>
    InvalidTransition,

    /// <summary>Dispatch or a tracking update without a registered shipment (<c>409 shipment-required</c>).</summary>
    ShipmentRequired,

    /// <summary>A concurrent change won at the database; a backstop the row lock makes unexpected (<c>409 concurrency-conflict</c>).</summary>
    ConcurrencyConflict,
}

/// <summary>A use case's outcome, its value when it has one, and its validation errors or the facts of an invalid transition.</summary>
public sealed record CommandResult<T>(
    CommandStatus Status,
    T? Value = default,
    IReadOnlyDictionary<string, string[]>? Errors = null,
    string? CurrentStatus = null,
    string? Action = null)
{
    public static CommandResult<T> Of(CommandStatus status) => new(status);

    public static CommandResult<T> Invalid(IReadOnlyDictionary<string, string[]> errors) => new(CommandStatus.Invalid, Errors: errors);
}

/// <summary>
/// The precondition of a merchant write, read from <c>If-Match</c> by the API (ADR-037 section 8). The three cases are
/// kept apart because they behave differently: a missing header is refused before anything is read, and a malformed or
/// stale tag is refused only when the action is not a repeat.
/// </summary>
public readonly record struct EntityTagPrecondition
{
    private EntityTagPrecondition(EntityTagKind kind, int version)
    {
        Kind = kind;
        Version = version;
    }

    public EntityTagKind Kind { get; }

    public int Version { get; }

    /// <summary>No <c>If-Match</c> header.</summary>
    public static EntityTagPrecondition Missing => new(EntityTagKind.Missing, 0);

    /// <summary>A malformed, weak or wildcard tag: always <c>412</c>, even for a repeat (a client bug, not a lost answer).</summary>
    public static EntityTagPrecondition Malformed => new(EntityTagKind.Malformed, 0);

    /// <summary>A well-formed strong tag naming a version.</summary>
    public static EntityTagPrecondition ForVersion(int version) => new(EntityTagKind.Version, version);

    internal bool Matches(int currentVersion) => Kind == EntityTagKind.Version && Version == currentVersion;
}

public enum EntityTagKind
{
    Missing,
    Malformed,
    Version,
}

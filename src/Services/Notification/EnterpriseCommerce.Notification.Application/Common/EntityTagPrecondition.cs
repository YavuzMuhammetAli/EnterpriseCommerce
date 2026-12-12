namespace EnterpriseCommerce.Notification.Application.Common;

/// <summary>
/// The precondition of a preference change, read from <c>If-Match</c> by the API (NOTIFICATION_API_CONTRACT.md section 4.2). A
/// missing header is refused with <c>428</c>; a malformed, weak or wildcard tag, or one that is not current, with <c>412</c>.
/// </summary>
public readonly record struct EntityTagPrecondition
{
    private EntityTagPrecondition(EntityTagKind kind, long version)
    {
        Kind = kind;
        Version = version;
    }

    public EntityTagKind Kind { get; }

    public long Version { get; }

    /// <summary>No <c>If-Match</c> header.</summary>
    public static EntityTagPrecondition Missing => new(EntityTagKind.Missing, 0);

    /// <summary>A malformed, weak or wildcard tag.</summary>
    public static EntityTagPrecondition Malformed => new(EntityTagKind.Malformed, 0);

    /// <summary>A well-formed strong tag naming a version.</summary>
    public static EntityTagPrecondition ForVersion(long version) => new(EntityTagKind.Version, version);
}

public enum EntityTagKind
{
    Missing,
    Malformed,
    Version,
}

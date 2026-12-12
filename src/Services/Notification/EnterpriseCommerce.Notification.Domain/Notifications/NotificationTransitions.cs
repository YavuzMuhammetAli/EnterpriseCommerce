namespace EnterpriseCommerce.Notification.Domain.Notifications;

/// <summary>The verdict of the transition table for one pair of states.</summary>
public enum TransitionVerdict
{
    /// <summary>The transition happens.</summary>
    Allowed = 0,

    /// <summary>The target already holds: nothing changes (ADR-040 section 3).</summary>
    NoOp = 1,

    /// <summary>The pair is not in the table.</summary>
    Forbidden = 2,
}

/// <summary>
/// The only source of allowed status transitions (ADR-040 section 3). Every pair is unit-tested.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>Pending</c> and <c>RetryScheduled</c> to <c>Processing</c>: the lease claim.</item>
/// <item><c>Processing</c> to <c>Processing</c>: another worker claims a row whose lease expired. It is the one real
/// transition from a state to itself.</item>
/// <item>From <c>Processing</c>: to <c>Sent</c>, <c>RetryScheduled</c>, <c>Failed</c>, <c>Suppressed</c> and
/// <c>RequiresIntervention</c>.</item>
/// <item>From <c>RequiresIntervention</c>: to <c>Pending</c> (the operator requeue) and to <c>Failed</c> (only when the
/// maximum age has passed, code <c>intervention-expired</c>).</item>
/// <item>Terminal states (<c>Sent</c>, <c>Failed</c>, <c>Suppressed</c>) have no way out.</item>
/// </list>
/// </remarks>
public static class NotificationTransitions
{
    private static readonly HashSet<(NotificationStatus From, NotificationStatus To)> Allowed =
    [
        (NotificationStatus.Pending, NotificationStatus.Processing),
        (NotificationStatus.RetryScheduled, NotificationStatus.Processing),
        (NotificationStatus.Processing, NotificationStatus.Processing),
        (NotificationStatus.Processing, NotificationStatus.Sent),
        (NotificationStatus.Processing, NotificationStatus.RetryScheduled),
        (NotificationStatus.Processing, NotificationStatus.Failed),
        (NotificationStatus.Processing, NotificationStatus.Suppressed),
        (NotificationStatus.Processing, NotificationStatus.RequiresIntervention),
        (NotificationStatus.RequiresIntervention, NotificationStatus.Pending),
        (NotificationStatus.RequiresIntervention, NotificationStatus.Failed),
    ];

    /// <summary>Every allowed pair, for the exhaustive tests.</summary>
    public static IReadOnlyCollection<(NotificationStatus From, NotificationStatus To)> AllowedPairs => Allowed;

    public static TransitionVerdict Evaluate(NotificationStatus from, NotificationStatus to)
    {
        if (Allowed.Contains((from, to)))
        {
            return TransitionVerdict.Allowed;
        }

        return from == to ? TransitionVerdict.NoOp : TransitionVerdict.Forbidden;
    }
}

/// <summary>A forbidden transition, or a behaviour called in a state that does not allow it. A programming error, never user input.</summary>
public sealed class InvalidNotificationTransitionException : InvalidOperationException
{
    public InvalidNotificationTransitionException()
    {
    }

    public InvalidNotificationTransitionException(string message)
        : base(message)
    {
    }

    public InvalidNotificationTransitionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

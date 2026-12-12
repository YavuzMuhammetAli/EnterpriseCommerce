namespace EnterpriseCommerce.Notification.Infrastructure.Processing;

/// <summary>
/// The operator statements of the runbook (ADR-040 section 3). The tests run exactly this text, and
/// <c>docs/operations/NOTIFICATION_OPERATIONS.md</c> (M8) copies it verbatim: a documentation test compares the two.
/// </summary>
internal static class OperatorRunbook
{
    /// <summary>
    /// Requeues one notification that needs an operator. One statement, atomic and idempotent: it changes only a notification that is
    /// still <c>RequiresIntervention</c> and not past its maximum age (a security email whose content expired is never requeued),
    /// makes it due now, starts a fresh send budget (the attempts so far no longer count against the limit and the backoff
    /// restarts) and records the operator in <c>LastErrorCode</c>, which the next outcome overwrites. The operator is a
    /// lower-case token of letters, digits and hyphens (at most 50 characters); anything else fails the column's check and
    /// changes nothing. It returns the number of notifications requeued (0 or 1). Attempt numbers keep increasing.
    /// </summary>
    public const string RequeueSql = """
        UPDATE [Notifications]
        SET [Status] = 'Pending', [NextAttemptAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
            [SendBudgetStart] = [Attempts], [Deferrals] = 0, [LeaseOwner] = NULL, [LeaseUntil] = NULL,
            [LastErrorCode] = LEFT(CONCAT('requeued-by-', @operator), 64)
        WHERE [Id] = @id AND [Status] = 'RequiresIntervention' AND [ExpiresAt] > TODATETIMEOFFSET(SYSUTCDATETIME(), 0);
        SELECT @@ROWCOUNT;
        """;

    /// <summary>The notifications that need an operator, oldest first.</summary>
    public const string InterventionListSql = """
        SELECT TOP (50) [Id], [Kind], [LastErrorCode], [Attempts], [CreatedAt], [ExpiresAt]
        FROM [Notifications]
        WHERE [Status] = 'RequiresIntervention'
        ORDER BY [CreatedAt];
        """;
}

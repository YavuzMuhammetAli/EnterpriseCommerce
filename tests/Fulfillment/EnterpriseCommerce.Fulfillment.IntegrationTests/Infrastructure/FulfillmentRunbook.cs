namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;

/// <summary>
/// The operator procedures of FULFILLMENT_OPERATIONS.md, verbatim, so that the tests run exactly what the runbook tells an
/// operator to run (a test checks that the document still contains them).
/// </summary>
internal static class FulfillmentRunbook
{
    /// <summary>
    /// FULFILLMENT_OPERATIONS.md section 5: requeues one rejected intake, atomically, recording the operator. Idempotent: it
    /// changes nothing unless the intake is still rejected (a closed or fulfilled intake is never requeued). It returns the
    /// number of intakes requeued (0 or 1).
    /// </summary>
    public const string RequeueSql = """
        UPDATE [OrderIntakes]
        SET [State] = 'AwaitingSnapshot', [Attempts] = 0, [LeaseUntil] = NULL, [LastError] = LEFT(CONCAT('requeued:', @operator), 64),
            [NextAttemptAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0), [UpdatedAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
        WHERE [OrderId] = @orderId AND [State] = 'Rejected';
        SELECT @@ROWCOUNT;
        """;
}

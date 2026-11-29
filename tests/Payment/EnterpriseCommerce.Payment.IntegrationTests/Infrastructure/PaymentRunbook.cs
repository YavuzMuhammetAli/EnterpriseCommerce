namespace EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;

/// <summary>
/// The operator procedures of PAYMENT_OPERATIONS.md, verbatim, so that the tests run exactly what the runbook tells an
/// operator to run (a test checks that the document still contains them).
/// </summary>
internal static class PaymentRunbook
{
    /// <summary>
    /// PAYMENT_OPERATIONS.md section 5: requeues one payment that requires intervention, in one transaction, with an
    /// audited history record. Idempotent: it changes nothing unless the payment requires intervention. It returns the
    /// number of payments requeued (0 or 1).
    /// </summary>
    public const string RequeueSql = """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @requeued TABLE ([Version] int, [Status] varchar(32));
        UPDATE [Payments]
        SET [Status] = [ResumeStatus], [ResumeStatus] = NULL, [InterventionReason] = NULL, [Attempts] = 0,
            [StepStartedAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0), [NextAttemptAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
            [UpdatedAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0), [Version] = [Version] + 1, [LeaseOwner] = NULL, [LeaseExpiresAt] = NULL
        OUTPUT inserted.[Version], inserted.[Status] INTO @requeued
        WHERE [Id] = @paymentId AND [Status] = 'RequiresIntervention';
        INSERT INTO [PaymentTransitions] ([PaymentId], [Version], [FromStatus], [ToStatus], [Reason], [CorrelationId], [CausationId], [At])
        SELECT @paymentId, [Version], 'RequiresIntervention', [Status], 'OperatorRequeue', @operator, @operator, TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
        FROM @requeued;
        COMMIT;
        SELECT COUNT(*) FROM @requeued;
        """;
}

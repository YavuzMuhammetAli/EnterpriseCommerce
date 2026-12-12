using EnterpriseCommerce.Notification.Domain.Notifications;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.UnitTests.Domain;

/// <summary>Restoring an aggregate from storage keeps every fact and lets it behave exactly as the original did.</summary>
public sealed class NotificationRestoreTests
{
    private static NotificationSnapshot SnapshotOf(NotificationAggregate n) => new()
    {
        Id = n.Id,
        KindKey = n.Kind.Key,
        IdempotencyKey = n.IdempotencyKey,
        SourceEventId = n.SourceEventId,
        CorrelationId = n.CorrelationId,
        CausationId = n.CausationId,
        TenantId = n.TenantId,
        OrderId = n.OrderId,
        RecipientSubject = n.RecipientSubject,
        TemplateData = n.TemplateData.Values,
        TemplateVersion = n.TemplateVersion,
        Culture = n.Culture,
        Status = n.Status,
        AttemptCount = n.Attempts,
        SendBudgetStart = n.SendBudgetStart,
        Deferrals = n.Deferrals,
        NextAttemptAt = n.NextAttemptAt,
        LeaseOwner = n.LeaseOwner,
        LeaseUntil = n.LeaseUntil,
        ExpiresAt = n.ExpiresAt,
        LastErrorCode = n.LastErrorCode,
        ProviderMessageId = n.ProviderMessageId,
        CreatedAt = n.CreatedAt,
        SentAt = n.SentAt,
        CompletedAt = n.CompletedAt,
        DeliveryAttempts = [.. n.DeliveryAttempts.Reverse()],
    };

    [Fact]
    public void ARestoredNotification_HoldsEveryFact_AndItsAttemptsInOrder()
    {
        var original = TestData.Claimed(TestData.Customer());
        original.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy);
        original.RecordOutcome(TestData.Owner, new AttemptResult(AttemptOutcome.Transient, "smtp-421", null, 40), TestData.T0.AddSeconds(1), TestData.Policy, TestData.NoJitter);

        var restored = NotificationAggregate.Restore(SnapshotOf(original));

        Assert.Equal(original.Id, restored.Id);
        Assert.Equal(
            (original.Kind, original.Status, original.Attempts, original.Deferrals, original.NextAttemptAt, original.LastErrorCode, original.ExpiresAt, original.Reference),
            (restored.Kind, restored.Status, restored.Attempts, restored.Deferrals, restored.NextAttemptAt, restored.LastErrorCode, restored.ExpiresAt, restored.Reference));
        Assert.Equal(original.TemplateData.Values, restored.TemplateData.Values);
        Assert.Equal([1], restored.DeliveryAttempts.Select(a => a.Number));
        Assert.Equal(AttemptOutcome.Transient, restored.DeliveryAttempts[0].Outcome);
    }

    [Fact]
    public void ARestoredNotification_ContinuesTheLifecycle()
    {
        var original = TestData.Customer();
        var restored = NotificationAggregate.Restore(SnapshotOf(original));

        Assert.Equal(ClaimResult.Claimed, restored.Claim(TestData.Owner, TestData.T0.AddMinutes(1), TestData.T0, TestData.Policy, TestData.NoJitter));
        restored.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy);
        restored.RecordOutcome(TestData.Owner, new AttemptResult(AttemptOutcome.Accepted, null, "id-1", 5), TestData.T0.AddSeconds(2), TestData.Policy, TestData.NoJitter);

        Assert.Equal((NotificationStatus.Sent, "id-1"), (restored.Status, restored.ProviderMessageId));
    }

    [Fact]
    public void ARestoredInFlightAttempt_BecomesAmbiguous_WhenItsLeaseIsRecovered()
    {
        var crashed = TestData.Claimed(TestData.Customer());
        crashed.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy);
        var restored = NotificationAggregate.Restore(SnapshotOf(crashed));

        var later = TestData.T0.AddMinutes(5);
        var result = restored.Claim("worker-b", later.AddMinutes(1), later, TestData.Policy, TestData.NoJitter);

        Assert.Equal((ClaimResult.Resolved, NotificationStatus.RetryScheduled), (result, restored.Status));
        Assert.Equal(AttemptOutcome.Ambiguous, restored.DeliveryAttempts[0].Outcome);
    }

    [Fact]
    public void ARestoredSendBudgetStart_CountsOnlyTheAttemptsAfterIt()
    {
        var snapshot = SnapshotOf(TestData.Customer()) with { AttemptCount = 3, SendBudgetStart = 3, Status = NotificationStatus.RequiresIntervention, NextAttemptAt = null, LastErrorCode = "ambiguous-twice" };

        var restored = NotificationAggregate.Restore(snapshot);

        Assert.Equal((3, 0), (restored.Attempts, restored.BudgetAttempts));
        Assert.Equal(RequeueResult.Requeued, restored.Requeue(TestData.T0.AddMinutes(1)));
    }

    [Fact]
    public void AKindOutsideTheCatalog_CannotBeRestored()
    {
        var snapshot = SnapshotOf(TestData.Customer()) with { KindKey = "newsletter" };

        Assert.Throws<ArgumentException>(() => NotificationAggregate.Restore(snapshot));
    }
}

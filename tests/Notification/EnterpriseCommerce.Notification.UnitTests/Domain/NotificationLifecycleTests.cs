using EnterpriseCommerce.Notification.Domain.Notifications;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.UnitTests.Domain;

public sealed class NotificationCreationTests
{
    [Fact]
    public void ACustomerNotification_StartsPendingAndDueNow_WithNoRecipientAndNoAddress()
    {
        var notification = TestData.Customer();

        Assert.Equal(NotificationStatus.Pending, notification.Status);
        Assert.Equal(TestData.T0, notification.NextAttemptAt);
        Assert.Equal(TestData.T0, notification.CreatedAt);
        Assert.Equal(TestData.T0.AddHours(24), notification.ExpiresAt);
        Assert.Equal(0, notification.Attempts);
        Assert.Equal(0, notification.Deferrals);
        Assert.Null(notification.RecipientSubject);
        Assert.Null(notification.SentAt);
        Assert.Null(notification.CompletedAt);
        Assert.Null(notification.LeaseOwner);
        Assert.Equal(NotificationChannel.Email, notification.Channel);
        Assert.Equal(NotificationCategory.OrderUpdates, notification.Category);
        Assert.Equal(RecipientRole.Customer, notification.RecipientRole);
        Assert.Equal(TestData.OrderNumber, notification.Reference);
        Assert.Equal(NotificationKind.OrderConfirmed.TemplateVersion, notification.TemplateVersion);
        Assert.Empty(notification.DeliveryAttempts);
        Assert.False(notification.IsFanOutParent);
    }

    [Fact]
    public void AMerchantNotificationWithoutARecipient_IsTheFanOutParent() => Assert.True(TestData.MerchantParent().IsFanOutParent);

    [Fact]
    public void ASecurityEmail_HasNoTenantOrderOrSubject_AndTheMaxAgeOfItsPurpose()
    {
        var reset = TestData.Security(SecurityEmailPurpose.Reset);
        Assert.Equal(TestData.T0.AddHours(1), reset.ExpiresAt);
        Assert.Equal(RecipientRole.AccountHolder, reset.RecipientRole);
        Assert.Equal(NotificationCategory.Security, reset.Category);
        Assert.Null(reset.TenantId);
        Assert.Null(reset.OrderId);
        Assert.Null(reset.Reference);

        Assert.Equal(TestData.T0.AddMinutes(10), TestData.Security(expiresAt: TestData.T0.AddMinutes(10)).ExpiresAt);
    }

    [Fact]
    public void AStagedSuppressedRow_IsTerminalFromTheStart_AndNeverDue()
    {
        var kind = NotificationKind.OrderConfirmed;
        var notification = NotificationAggregate.CreateSuppressed(
            Guid.CreateVersion7(), kind, IdempotencyKeys.Customer(kind, TestData.OrderId), TestData.Origin, TestData.TenantId, TestData.OrderId, null, TestData.Data(kind), "en", TestData.T0, "stale-fact");

        Assert.Equal(NotificationStatus.Suppressed, notification.Status);
        Assert.Equal("stale-fact", notification.LastErrorCode);
        Assert.Equal(TestData.T0, notification.CompletedAt);
        Assert.Null(notification.NextAttemptAt);
        Assert.Null(notification.SentAt);
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.Claim(TestData.Owner, TestData.T0.AddMinutes(1), TestData.T0, TestData.Policy, TestData.NoJitter));
    }

    [Fact]
    public void AMerchantChild_CopiesTheParent_ForOneSubject()
    {
        var parent = TestData.MerchantParent();
        var child = NotificationAggregate.CreateMerchantChild(parent, "sub-9", Guid.CreateVersion7(), TestData.T0.AddMinutes(1));

        Assert.Equal(IdempotencyKeys.MerchantChild(TestData.OrderId, "sub-9"), child.IdempotencyKey);
        Assert.Equal("sub-9", child.RecipientSubject);
        Assert.Equal(parent.TenantId, child.TenantId);
        Assert.Equal(parent.OrderId, child.OrderId);
        Assert.Equal(parent.SourceEventId, child.SourceEventId);
        Assert.Equal(parent.CorrelationId, child.CorrelationId);
        Assert.Equal(parent.ExpiresAt, child.ExpiresAt);
        Assert.Equal(NotificationStatus.Pending, child.Status);
        Assert.False(child.IsFanOutParent);
        Assert.Equal(parent.TemplateData.Values, child.TemplateData.Values);
        Assert.Throws<InvalidNotificationTransitionException>(() => NotificationAggregate.CreateMerchantChild(child, "sub-10", Guid.CreateVersion7(), TestData.T0));
    }

    private sealed record Args(
        Guid Id,
        string Key,
        NotificationOrigin Origin,
        Guid? TenantId,
        Guid? OrderId,
        string? Subject,
        TemplateData Data,
        string Culture)
    {
        public static Args Valid { get; } = new(
            Guid.CreateVersion7(),
            "order-confirmed:key",
            TestData.Origin,
            TestData.TenantId,
            TestData.OrderId,
            null,
            TestData.Data(NotificationKind.OrderConfirmed),
            "en");

        public NotificationAggregate Create() =>
            NotificationAggregate.Create(Id, NotificationKind.OrderConfirmed, Key, Origin, TenantId, OrderId, Subject, Data, Culture, TestData.T0);
    }

    public static TheoryData<string, Action> InvalidCreations() => new()
    {
        { "empty id", () => (Args.Valid with { Id = Guid.Empty }).Create() },
        { "empty key", () => (Args.Valid with { Key = " " }).Create() },
        { "key too long", () => (Args.Valid with { Key = new string('k', 201) }).Create() },
        { "correlation too long", () => (Args.Valid with { Origin = new NotificationOrigin(null, new string('c', 65), null) }).Create() },
        { "empty causation", () => (Args.Valid with { Origin = new NotificationOrigin(null, null, string.Empty) }).Create() },
        { "culture with a digit", () => (Args.Valid with { Culture = "en1" }).Create() },
        { "empty culture", () => (Args.Valid with { Culture = string.Empty }).Create() },
        { "order notification without a tenant", () => (Args.Valid with { TenantId = null }).Create() },
        { "order notification with an empty tenant", () => (Args.Valid with { TenantId = Guid.Empty }).Create() },
        { "order notification without an order", () => (Args.Valid with { OrderId = null }).Create() },
        { "customer with a subject at creation", () => (Args.Valid with { Subject = "sub-1" }).Create() },
        { "data of another kind", () => (Args.Valid with { Data = TestData.Data(NotificationKind.OrderExpired) }).Create() },
        { "security email with a tenant", () => MakeSecurity(tenantId: TestData.TenantId) },
        { "security email with a subject", () => MakeSecurity(subject: "sub-1") },
        { "security email with data", () => MakeSecurity(data: TestData.Data(NotificationKind.OrderExpired)) },
        { "security email already expired", () => MakeSecurity(expiresAt: TestData.T0) },
    };

    [Theory]
    [MemberData(nameof(InvalidCreations))]
    public void AnInvariantViolation_IsRefused(string reason, Action create)
    {
        Assert.NotEmpty(reason);
        Assert.Throws<ArgumentException>(create);
    }

    private static NotificationAggregate MakeSecurity(Guid? tenantId = null, string? subject = null, TemplateData? data = null, DateTimeOffset? expiresAt = null) =>
        NotificationAggregate.Create(
            Guid.CreateVersion7(), NotificationKind.AccountConfirmation, "security:svc-identity:x", TestData.Origin, tenantId, null, subject, data ?? TemplateData.Empty, "en", TestData.T0, expiresAt);
}

public sealed class NotificationClaimTests
{
    [Fact]
    public void ADuePendingNotification_IsClaimedUnderALease()
    {
        var notification = TestData.Customer();

        var result = notification.Claim("worker-a", TestData.T0.AddMinutes(2), TestData.T0, TestData.Policy, TestData.NoJitter);

        Assert.Equal(ClaimResult.Claimed, result);
        Assert.Equal(NotificationStatus.Processing, notification.Status);
        Assert.Equal("worker-a", notification.LeaseOwner);
        Assert.Equal(TestData.T0.AddMinutes(2), notification.LeaseUntil);
    }

    [Fact]
    public void ANotificationNotYetDue_IsNotClaimed()
    {
        var notification = TestData.Customer();
        Assert.Throws<InvalidNotificationTransitionException>(() =>
            notification.Claim("worker-a", TestData.T0.AddMinutes(2), TestData.T0.AddSeconds(-1), TestData.Policy, TestData.NoJitter));
        Assert.Equal(NotificationStatus.Pending, notification.Status);
    }

    [Fact]
    public void ALeaseInThePast_IsRefused() =>
        Assert.Throws<ArgumentException>(() => TestData.Customer().Claim("worker-a", TestData.T0, TestData.T0, TestData.Policy, TestData.NoJitter));

    [Fact]
    public void ARetryScheduledNotification_IsClaimedOnlyOnceItsTimeHasCome()
    {
        var notification = TestData.Claimed(TestData.Customer());
        notification.DeferForResolution(TestData.Owner, "order-unavailable", TestData.T0, TestData.Policy, TestData.NoJitter);
        var due = notification.NextAttemptAt!.Value;

        Assert.Throws<InvalidNotificationTransitionException>(() =>
            notification.Claim("worker-b", due.AddMinutes(2), due.AddSeconds(-1), TestData.Policy, TestData.NoJitter));
        Assert.Equal(ClaimResult.Claimed, notification.Claim("worker-b", due.AddMinutes(2), due, TestData.Policy, TestData.NoJitter));
        Assert.Equal("worker-b", notification.LeaseOwner);
    }

    [Fact]
    public void ALiveLease_CannotBeTakenOver()
    {
        var notification = TestData.Claimed(TestData.Customer());
        Assert.Throws<InvalidNotificationTransitionException>(() =>
            notification.Claim("worker-b", TestData.T0.AddMinutes(10), TestData.T0.AddMinutes(1), TestData.Policy, TestData.NoJitter));
        Assert.Equal("worker-a", notification.LeaseOwner);
    }

    [Fact]
    public void AnExpiredLeaseWithNoAttemptInFlight_IsTakenOver_ProcessingToProcessing()
    {
        var notification = TestData.Claimed(TestData.Customer());
        var later = TestData.T0.AddMinutes(3);

        var result = notification.Claim("worker-b", later.AddMinutes(2), later, TestData.Policy, TestData.NoJitter);

        Assert.Equal(ClaimResult.Claimed, result);
        Assert.Equal(NotificationStatus.Processing, notification.Status);
        Assert.Equal("worker-b", notification.LeaseOwner);
        Assert.Equal(0, notification.Attempts);
    }

    [Fact]
    public void AnExpiredLeaseWithAnInFlightAttempt_CountsTheAttemptAsAmbiguous_AndSchedulesTheOneRetry()
    {
        var notification = TestData.Claimed(TestData.Customer());
        notification.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy);
        var later = TestData.T0.AddMinutes(3);

        var result = notification.Claim("worker-b", later.AddMinutes(2), later, TestData.Policy, TestData.NoJitter);

        Assert.Equal(ClaimResult.Resolved, result);
        Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);
        Assert.Equal(later + TimeSpan.FromSeconds(30), notification.NextAttemptAt);
        Assert.Null(notification.LeaseOwner);
        Assert.Equal("ambiguous", notification.LastErrorCode);
        var attempt = Assert.Single(notification.DeliveryAttempts);
        Assert.Equal(AttemptOutcome.Ambiguous, attempt.Outcome);
        Assert.Equal("lease-expired", attempt.ErrorCode);
        Assert.Equal(later, attempt.CompletedAt);
    }

    [Fact]
    public void ASecondLeaseRecoveryOfAnInFlightAttempt_NeedsAnOperator()
    {
        var notification = TestData.Claimed(TestData.Customer());
        notification.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy);
        var first = TestData.T0.AddMinutes(3);
        notification.Claim("worker-b", first.AddMinutes(2), first, TestData.Policy, TestData.NoJitter);
        var due = notification.NextAttemptAt!.Value;

        notification.Claim("worker-c", due.AddMinutes(2), due, TestData.Policy, TestData.NoJitter);
        notification.StartAttempt("worker-c", due, TestData.Policy);
        var second = due.AddMinutes(3);
        var result = notification.Claim("worker-d", second.AddMinutes(2), second, TestData.Policy, TestData.NoJitter);

        Assert.Equal(ClaimResult.Resolved, result);
        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
        Assert.Equal("ambiguous-twice", notification.LastErrorCode);
        Assert.Equal(2, notification.DeliveryAttempts.Count);
    }

    [Theory]
    [InlineData(NotificationStatus.Sent)]
    [InlineData(NotificationStatus.Failed)]
    [InlineData(NotificationStatus.Suppressed)]
    [InlineData(NotificationStatus.RequiresIntervention)]
    public void ANotificationThatIsDoneOrWaitsForAnOperator_IsNeverClaimed(NotificationStatus target)
    {
        var notification = Reach(target);
        Assert.Throws<InvalidNotificationTransitionException>(() =>
            notification.Claim("worker-b", TestData.T0.AddDays(2), TestData.T0.AddDays(1), TestData.Policy, TestData.NoJitter));
    }

    internal static NotificationAggregate Reach(NotificationStatus target)
    {
        var notification = TestData.Claimed(TestData.Customer());
        switch (target)
        {
            case NotificationStatus.Sent:
                notification.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy);
                notification.RecordOutcome(TestData.Owner, new AttemptResult(AttemptOutcome.Accepted, null, "id-1", 10), TestData.T0, TestData.Policy, TestData.NoJitter);
                break;
            case NotificationStatus.Failed:
                notification.Fail(TestData.Owner, "max-age", TestData.T0);
                break;
            case NotificationStatus.Suppressed:
                notification.Suppress(TestData.Owner, "preference-disabled", TestData.T0);
                break;
            case NotificationStatus.RequiresIntervention:
                notification.RequireIntervention(TestData.Owner, "order-not-found", TestData.T0);
                break;
        }

        return notification;
    }
}

public sealed class NotificationAttemptTests
{
    private static NotificationAggregate WithAttempt(out DeliveryAttempt attempt)
    {
        var notification = TestData.Claimed(TestData.Customer());
        attempt = notification.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy);
        return notification;
    }

    private static void Record(NotificationAggregate notification, AttemptOutcome outcome, string? code = null, string? providerId = null, DateTimeOffset? at = null, IJitterSource? jitter = null) =>
        notification.RecordOutcome(TestData.Owner, new AttemptResult(outcome, code, providerId, 25), at ?? TestData.T0, TestData.Policy, jitter ?? TestData.NoJitter);

    [Fact]
    public void StartingAnAttempt_WritesAnInFlightRecordBeforeTheSend()
    {
        var notification = WithAttempt(out var attempt);

        Assert.Equal(1, notification.Attempts);
        Assert.Equal(1, attempt.Number);
        Assert.Equal(AttemptOutcome.InFlight, attempt.Outcome);
        Assert.Equal(TestData.T0, attempt.StartedAt);
        Assert.Null(attempt.CompletedAt);
        Assert.Same(attempt, Assert.Single(notification.DeliveryAttempts));
    }

    [Fact]
    public void ASecondAttemptCannotStartWhileOneIsInFlight()
    {
        var notification = WithAttempt(out _);
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy));
    }

    [Fact]
    public void AcceptedMessage_IsSent_SetsSentAtAndTheProviderId()
    {
        var notification = WithAttempt(out var attempt);

        Record(notification, AttemptOutcome.Accepted, providerId: "queued-1", at: TestData.T0.AddSeconds(2));

        Assert.Equal(NotificationStatus.Sent, notification.Status);
        Assert.Equal(TestData.T0.AddSeconds(2), notification.SentAt);
        Assert.Equal(TestData.T0.AddSeconds(2), notification.CompletedAt);
        Assert.Equal("queued-1", notification.ProviderMessageId);
        Assert.Null(notification.LastErrorCode);
        Assert.Null(notification.LeaseOwner);
        Assert.Equal(AttemptOutcome.Accepted, attempt.Outcome);
        Assert.Equal(25, attempt.DurationMs);
        Assert.Equal("queued-1", attempt.ProviderMessageId);
    }

    [Fact]
    public void ATransientFailure_SchedulesARetryWithTheBackoff_AndReleasesTheLease()
    {
        var notification = WithAttempt(out _);

        Record(notification, AttemptOutcome.Transient, "smtp-421", at: TestData.T0.AddSeconds(1));

        Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);
        Assert.Equal(TestData.T0.AddSeconds(1) + TimeSpan.FromSeconds(30), notification.NextAttemptAt);
        Assert.Equal("smtp-421", notification.LastErrorCode);
        Assert.Equal(1, notification.Deferrals);
        Assert.Null(notification.LeaseOwner);
        Assert.Null(notification.SentAt);
        Assert.Null(notification.ProviderMessageId);
    }

    [Fact]
    public void TheBackoffGrows_WithEveryDeferral_AndTheJitterIsApplied()
    {
        var notification = TestData.Customer();
        var now = TestData.T0;
        var expected = new[] { 30d, 60, 120, 240, 480, 960, 1800 };

        for (var attempt = 0; attempt < 7; attempt++)
        {
            notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
            notification.StartAttempt(TestData.Owner, now, TestData.Policy);
            Record(notification, AttemptOutcome.Transient, "smtp-451", at: now);
            Assert.Equal(TimeSpan.FromSeconds(expected[attempt]), notification.NextAttemptAt - now);
            now = notification.NextAttemptAt!.Value;
        }

        Assert.Equal(7, notification.Deferrals);
    }

    [Fact]
    public void TheEighthTransientFailure_ExhaustsTheAttempts_AndFails()
    {
        var notification = TestData.Customer();
        var now = TestData.T0;

        for (var attempt = 1; attempt <= 8; attempt++)
        {
            notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
            notification.StartAttempt(TestData.Owner, now, TestData.Policy);
            Record(notification, AttemptOutcome.Transient, "smtp-451", at: now);
            if (attempt < 8)
            {
                Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);
                now = notification.NextAttemptAt!.Value;
            }
        }

        Assert.Equal(NotificationStatus.Failed, notification.Status);
        Assert.Equal("attempts-exhausted", notification.LastErrorCode);
        Assert.Equal(8, notification.Attempts);
        Assert.Equal(8, notification.DeliveryAttempts.Count);
        Assert.Null(notification.NextAttemptAt);
        Assert.Equal(now, notification.CompletedAt);
    }

    [Fact]
    public void ResolutionDeferrals_RaiseTheBackoff_ButConsumeNoSendAttempt()
    {
        var notification = TestData.Customer();
        var now = TestData.T0;

        for (var i = 0; i < 10; i++)
        {
            notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
            notification.DeferForResolution(TestData.Owner, "order-unavailable", now, TestData.Policy, TestData.NoJitter);
            now = notification.NextAttemptAt!.Value;
        }

        Assert.Equal(0, notification.Attempts);
        Assert.Equal(10, notification.Deferrals);
        Assert.Empty(notification.DeliveryAttempts);
        Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);

        // The exponent counted every deferral, so the delay is at the cap now.
        notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
        notification.DeferForResolution(TestData.Owner, "order-unavailable", now, TestData.Policy, TestData.NoJitter);
        Assert.Equal(TimeSpan.FromMinutes(30), notification.NextAttemptAt - now);
    }

    [Fact]
    public void SendsAndDeferrals_ShareOneBackoffExponent_ButOnlySendsCountTowardTheLimit()
    {
        var notification = TestData.Customer();
        var now = TestData.T0;
        notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
        notification.DeferForResolution(TestData.Owner, "address-unavailable", now, TestData.Policy, TestData.NoJitter);
        now = notification.NextAttemptAt!.Value;
        notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
        notification.StartAttempt(TestData.Owner, now, TestData.Policy);
        Record(notification, AttemptOutcome.Transient, "smtp-421", at: now);

        // One deferral came first, so the send's retry is the second step: 60 seconds.
        Assert.Equal(TimeSpan.FromSeconds(60), notification.NextAttemptAt - now);
        Assert.Equal(1, notification.Attempts);
        Assert.Equal(2, notification.Deferrals);
    }

    [Fact]
    public void APermanentRejection_Fails_WithNoRetry()
    {
        var notification = WithAttempt(out _);
        Record(notification, AttemptOutcome.Permanent, "smtp-550");

        Assert.Equal(NotificationStatus.Failed, notification.Status);
        Assert.Equal("smtp-550", notification.LastErrorCode);
        Assert.Null(notification.NextAttemptAt);
        Assert.NotNull(notification.CompletedAt);
    }

    [Fact]
    public void AConfigurationError_NeedsAnOperator_AndIsNotTerminal()
    {
        var notification = WithAttempt(out _);
        Record(notification, AttemptOutcome.ConfigurationError, "smtp-535");

        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
        Assert.False(notification.IsTerminal);
        Assert.Null(notification.CompletedAt);
        Assert.Null(notification.NextAttemptAt);
        Assert.Equal("smtp-535", notification.LastErrorCode);
    }

    [Fact]
    public void TheFirstAmbiguousOutcome_RetriesOnce_TheSecondNeedsAnOperator()
    {
        var notification = WithAttempt(out _);
        Record(notification, AttemptOutcome.Ambiguous, "timeout-after-data");

        Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);
        Assert.Equal("ambiguous", notification.LastErrorCode);
        var due = notification.NextAttemptAt!.Value;

        notification.Claim(TestData.Owner, due.AddMinutes(2), due, TestData.Policy, TestData.NoJitter);
        notification.StartAttempt(TestData.Owner, due, TestData.Policy);
        Record(notification, AttemptOutcome.Ambiguous, "timeout-after-data", at: due);

        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
        Assert.Equal("ambiguous-twice", notification.LastErrorCode);
        Assert.Equal(2, notification.Attempts);
    }

    [Fact]
    public void AnAmbiguousOutcomeAfterATransientOne_StillGetsItsOneRetry()
    {
        var notification = WithAttempt(out _);
        Record(notification, AttemptOutcome.Transient, "smtp-421");
        var due = notification.NextAttemptAt!.Value;
        notification.Claim(TestData.Owner, due.AddMinutes(2), due, TestData.Policy, TestData.NoJitter);
        notification.StartAttempt(TestData.Owner, due, TestData.Policy);

        Record(notification, AttemptOutcome.Ambiguous, "timeout-after-data", at: due);

        Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);
    }

    [Fact]
    public void AnAmbiguousOutcomeOnTheLastSendAttempt_NeedsAnOperator_NotAFailure()
    {
        var notification = TestData.Customer();
        var now = TestData.T0;
        for (var attempt = 1; attempt <= 8; attempt++)
        {
            notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
            notification.StartAttempt(TestData.Owner, now, TestData.Policy);
            Record(notification, attempt == 8 ? AttemptOutcome.Ambiguous : AttemptOutcome.Transient, "x", at: now);
            if (attempt < 8)
            {
                now = notification.NextAttemptAt!.Value;
            }
        }

        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
        Assert.Equal("ambiguous-attempts-exhausted", notification.LastErrorCode);
    }

    /// <summary>Eight sends, the last one a configuration error: RequiresIntervention with the budget spent.</summary>
    internal static (NotificationAggregate Notification, DateTimeOffset Now) SpendTheBudget()
    {
        var notification = TestData.Customer();
        var now = TestData.T0;
        for (var attempt = 1; attempt <= 8; attempt++)
        {
            notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
            notification.StartAttempt(TestData.Owner, now, TestData.Policy);
            Record(notification, attempt == 8 ? AttemptOutcome.ConfigurationError : AttemptOutcome.Transient, "x", at: now);
            now = notification.NextAttemptAt ?? now;
        }

        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
        return (notification, now);
    }

    [Fact]
    public void AfterARequeue_TheSendBudgetIsFresh_AndTheAttemptNumbersContinue()
    {
        var (notification, now) = SpendTheBudget();
        Assert.Equal(8, notification.BudgetAttempts);

        Assert.Equal(RequeueResult.Requeued, notification.Requeue(now));
        Assert.Equal(8, notification.SendBudgetStart);
        Assert.Equal(0, notification.BudgetAttempts);
        Assert.Equal(0, notification.Deferrals);
        notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);

        var attempt = notification.StartAttempt(TestData.Owner, now, TestData.Policy);

        Assert.Equal(9, attempt.Number);
        Assert.Equal(9, notification.Attempts);
        Assert.Equal(1, notification.BudgetAttempts);
        Assert.Equal(9, notification.DeliveryAttempts.Count);
    }

    [Fact]
    public void AfterARequeue_TheBackoffStartsOverAndTheLimitIsEightMore()
    {
        var (notification, now) = SpendTheBudget();
        notification.Requeue(now);

        for (var attempt = 1; attempt <= 8; attempt++)
        {
            notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
            notification.StartAttempt(TestData.Owner, now, TestData.Policy);
            Record(notification, AttemptOutcome.Transient, "x", at: now);
            if (attempt == 1)
            {
                Assert.Equal(TimeSpan.FromSeconds(30), notification.NextAttemptAt - now);
            }

            if (attempt < 8)
            {
                now = notification.NextAttemptAt!.Value;
            }
        }

        Assert.Equal(NotificationStatus.Failed, notification.Status);
        Assert.Equal(16, notification.Attempts);
    }

    [Fact]
    public void AfterARequeue_TheAmbiguityRuleStartsOver_FirstRetriesSecondNeedsAnOperator()
    {
        var notification = TestData.Customer();
        var now = TestData.T0;
        for (var round = 1; round <= 2; round++)
        {
            notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
            notification.StartAttempt(TestData.Owner, now, TestData.Policy);
            Record(notification, AttemptOutcome.Ambiguous, "timeout-after-data", at: now);
            now = notification.NextAttemptAt ?? now;
        }

        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
        Assert.Equal(RequeueResult.Requeued, notification.Requeue(now));

        notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
        notification.StartAttempt(TestData.Owner, now, TestData.Policy);
        Record(notification, AttemptOutcome.Ambiguous, "timeout-after-data", at: now);
        Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);

        now = notification.NextAttemptAt!.Value;
        notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
        notification.StartAttempt(TestData.Owner, now, TestData.Policy);
        Record(notification, AttemptOutcome.Ambiguous, "timeout-after-data", at: now);
        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
        Assert.Equal("ambiguous-twice", notification.LastErrorCode);
        Assert.Equal(4, notification.Attempts);
    }

    [Fact]
    public void ARequeueOfAnAmbiguousLastAttempt_IsNotAnImmediateIntervention()
    {
        var (notification, now) = SpendTheBudgetAmbiguously();
        Assert.Equal("ambiguous-attempts-exhausted", notification.LastErrorCode);

        notification.Requeue(now);
        notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
        notification.StartAttempt(TestData.Owner, now, TestData.Policy);
        Record(notification, AttemptOutcome.Accepted, providerId: "id", at: now);

        Assert.Equal(NotificationStatus.Sent, notification.Status);
    }

    private static (NotificationAggregate Notification, DateTimeOffset Now) SpendTheBudgetAmbiguously()
    {
        var notification = TestData.Customer();
        var now = TestData.T0;
        for (var attempt = 1; attempt <= 8; attempt++)
        {
            notification.Claim(TestData.Owner, now.AddMinutes(2), now, TestData.Policy, TestData.NoJitter);
            notification.StartAttempt(TestData.Owner, now, TestData.Policy);
            Record(notification, attempt == 8 ? AttemptOutcome.Ambiguous : AttemptOutcome.Transient, "x", at: now);
            now = notification.NextAttemptAt ?? now;
        }

        return (notification, now);
    }

    [Fact]
    public void AProviderMessageId_ExistsOnlyWithAcceptance()
    {
        var notification = WithAttempt(out _);
        Assert.Throws<ArgumentException>(() => Record(notification, AttemptOutcome.Transient, "smtp-421", providerId: "id"));
        Assert.Throws<ArgumentException>(() => Record(notification, AttemptOutcome.Accepted, providerId: new string('p', 257)));
    }

    [Fact]
    public void AResultIsNeverInFlight_AndNeedsAnAttemptInFlight()
    {
        var notification = WithAttempt(out _);
        Assert.Throws<ArgumentException>(() => Record(notification, AttemptOutcome.InFlight));

        Record(notification, AttemptOutcome.Permanent, "smtp-550");
        var other = TestData.Claimed(TestData.Customer());
        Assert.Throws<InvalidNotificationTransitionException>(() => Record(other, AttemptOutcome.Accepted));
    }

    [Theory]
    [InlineData("SMTP 550")]
    [InlineData("")]
    [InlineData("a-very-long-code-that-goes-on-and-on-and-on-and-on-and-on-and-on-and-over-the-bound")]
    public void AnErrorCodeThatIsNotBounded_IsRefused(string code)
    {
        var notification = WithAttempt(out _);
        Assert.Throws<ArgumentException>(() => Record(notification, AttemptOutcome.Permanent, code));
    }

    [Fact]
    public void ACompletedAttempt_IsNeverChanged()
    {
        var notification = WithAttempt(out var attempt);
        Record(notification, AttemptOutcome.Permanent, "smtp-550");

        Assert.Throws<InvalidNotificationTransitionException>(() => attempt.Complete(AttemptOutcome.Accepted, null, null, 1, TestData.T0));
    }
}

public sealed class NotificationConclusionTests
{
    [Fact]
    public void Suppress_Fail_AndIntervention_AreRecordedWithTheirCode()
    {
        var suppressed = TestData.Claimed(TestData.Customer());
        Assert.True(suppressed.Suppress(TestData.Owner, "recipient-ineligible", TestData.T0));
        Assert.Equal(NotificationStatus.Suppressed, suppressed.Status);
        Assert.Equal("recipient-ineligible", suppressed.LastErrorCode);
        Assert.Equal(TestData.T0, suppressed.CompletedAt);
        Assert.Null(suppressed.SentAt);
        Assert.Null(suppressed.LeaseOwner);

        var failed = TestData.Claimed(TestData.Customer());
        Assert.True(failed.Fail(TestData.Owner, "max-age", TestData.T0));
        Assert.Equal(NotificationStatus.Failed, failed.Status);
        Assert.Null(failed.SentAt);

        var intervention = TestData.Claimed(TestData.Customer());
        Assert.True(intervention.RequireIntervention(TestData.Owner, "recipient-contract-violation", TestData.T0));
        Assert.Equal(NotificationStatus.RequiresIntervention, intervention.Status);
        Assert.Null(intervention.CompletedAt);
    }

    [Fact]
    public void OnlyASentNotification_HasASentAt()
    {
        foreach (var target in new[] { NotificationStatus.Failed, NotificationStatus.Suppressed, NotificationStatus.RequiresIntervention })
        {
            Assert.Null(NotificationClaimTests.Reach(target).SentAt);
        }

        Assert.NotNull(NotificationClaimTests.Reach(NotificationStatus.Sent).SentAt);
    }

    [Fact]
    public void ARepeatedConclusion_IsANoOp()
    {
        var notification = TestData.Claimed(TestData.Customer());
        notification.Suppress(TestData.Owner, "preference-disabled", TestData.T0);

        Assert.False(notification.Suppress(TestData.Owner, "preference-disabled", TestData.T0.AddMinutes(1)));
        Assert.False(notification.Suppress("anyone", "other-code", TestData.T0.AddMinutes(2)));
        Assert.Equal("preference-disabled", notification.LastErrorCode);
        Assert.Equal(TestData.T0, notification.CompletedAt);
    }

    [Theory]
    [InlineData(NotificationStatus.Sent)]
    [InlineData(NotificationStatus.Failed)]
    [InlineData(NotificationStatus.Suppressed)]
    public void ATerminalNotification_RefusesEveryOtherTransition(NotificationStatus terminal)
    {
        var notification = NotificationClaimTests.Reach(terminal);

        if (terminal != NotificationStatus.Failed)
        {
            Assert.Throws<InvalidNotificationTransitionException>(() => notification.Fail(TestData.Owner, "x", TestData.T0));
        }

        if (terminal != NotificationStatus.Suppressed)
        {
            Assert.Throws<InvalidNotificationTransitionException>(() => notification.Suppress(TestData.Owner, "x", TestData.T0));
        }

        Assert.Throws<InvalidNotificationTransitionException>(() => notification.RequireIntervention(TestData.Owner, "x", TestData.T0));
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.DeferForResolution(TestData.Owner, "x", TestData.T0, TestData.Policy, TestData.NoJitter));
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.Requeue(TestData.T0));
        Assert.Equal(terminal, notification.Status);
    }

    [Fact]
    public void AnotherLeaseOwner_ChangesNothing()
    {
        var notification = TestData.Claimed(TestData.Customer());

        Assert.Throws<InvalidNotificationTransitionException>(() => notification.Suppress("worker-b", "x", TestData.T0));
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.StartAttempt("worker-b", TestData.T0, TestData.Policy));
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.DeferForResolution("worker-b", "x", TestData.T0, TestData.Policy, TestData.NoJitter));
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.AssignRecipientSubject("worker-b", "sub-1"));
        Assert.Equal(NotificationStatus.Processing, notification.Status);
        Assert.Equal(TestData.Owner, notification.LeaseOwner);
    }

    [Fact]
    public void ANotificationThatIsNotProcessing_RefusesWorkerCalls()
    {
        var pending = TestData.Customer();
        Assert.Throws<InvalidNotificationTransitionException>(() => pending.Suppress(TestData.Owner, "x", TestData.T0));
        Assert.Throws<InvalidNotificationTransitionException>(() => pending.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy));
    }

    [Fact]
    public void ConcludingWhileAnAttemptIsInFlight_IsRefused()
    {
        var notification = TestData.Claimed(TestData.Customer());
        notification.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy);

        Assert.Throws<InvalidNotificationTransitionException>(() => notification.Fail(TestData.Owner, "max-age", TestData.T0));
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.DeferForResolution(TestData.Owner, "x", TestData.T0, TestData.Policy, TestData.NoJitter));
    }

    [Fact]
    public void ACustomerLearnsItsSubjectOnce_AndAMerchantChildNeverFromOrder()
    {
        var customer = TestData.Claimed(TestData.Customer());
        customer.AssignRecipientSubject(TestData.Owner, "sub-1");
        customer.AssignRecipientSubject(TestData.Owner, "sub-1");
        Assert.Equal("sub-1", customer.RecipientSubject);
        Assert.Throws<InvalidNotificationTransitionException>(() => customer.AssignRecipientSubject(TestData.Owner, "sub-2"));
        Assert.Throws<ArgumentException>(() => customer.AssignRecipientSubject(TestData.Owner, new string('s', 129)));

        var child = NotificationAggregate.CreateMerchantChild(TestData.MerchantParent(), "sub-9", Guid.CreateVersion7(), TestData.T0);
        TestData.Claimed(child);
        Assert.Throws<InvalidNotificationTransitionException>(() => child.AssignRecipientSubject(TestData.Owner, "sub-9"));
    }
}

public sealed class NotificationRequeueTests
{
    [Fact]
    public void AnOperatorRequeue_ReturnsARequiresInterventionNotificationToPending_DueNow()
    {
        var notification = NotificationClaimTests.Reach(NotificationStatus.RequiresIntervention);
        var at = TestData.T0.AddHours(2);

        Assert.Equal(RequeueResult.Requeued, notification.Requeue(at));

        Assert.Equal(NotificationStatus.Pending, notification.Status);
        Assert.Equal(at, notification.NextAttemptAt);
        Assert.Null(notification.LastErrorCode);
        Assert.Null(notification.LeaseOwner);
        Assert.Equal(RequeueResult.NoOp, notification.Requeue(at.AddMinutes(1)));
    }

    [Fact]
    public void ARequeueKeepsTheAttemptHistory()
    {
        var notification = TestData.Claimed(TestData.Customer());
        notification.StartAttempt(TestData.Owner, TestData.T0, TestData.Policy);
        notification.RecordOutcome(TestData.Owner, new AttemptResult(AttemptOutcome.ConfigurationError, "smtp-535", null, 5), TestData.T0, TestData.Policy, TestData.NoJitter);

        notification.Requeue(TestData.T0.AddMinutes(30));

        Assert.Single(notification.DeliveryAttempts);
        Assert.Equal(1, notification.Attempts);
    }

    [Fact]
    public void AnExpiredNotification_IsNotRequeued()
    {
        var notification = NotificationClaimTests.Reach(NotificationStatus.RequiresIntervention);

        Assert.Equal(RequeueResult.Expired, notification.Requeue(notification.ExpiresAt));
        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
    }

    [Fact]
    public void ASecurityEmail_IsNotRequeuedOnceItsContentExpired()
    {
        var notification = TestData.Security(SecurityEmailPurpose.Reset);
        notification.Claim(TestData.Owner, TestData.T0.AddMinutes(2), TestData.T0, TestData.Policy, TestData.NoJitter);
        notification.RequireIntervention(TestData.Owner, "ambiguous-twice", TestData.T0);

        Assert.Equal(RequeueResult.Expired, notification.Requeue(TestData.T0.AddHours(1)));
        Assert.Equal(RequeueResult.Requeued, notification.Requeue(TestData.T0.AddMinutes(59)));
    }

    [Theory]
    [InlineData(NotificationStatus.Sent)]
    [InlineData(NotificationStatus.Failed)]
    [InlineData(NotificationStatus.Suppressed)]
    [InlineData(NotificationStatus.Processing)]
    public void OnlyRequiresInterventionLeavesByRequeue(NotificationStatus status)
    {
        var notification = status == NotificationStatus.Processing ? TestData.Claimed(TestData.Customer()) : NotificationClaimTests.Reach(status);
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.Requeue(TestData.T0));
    }
}

public sealed class NotificationInterventionExpiryTests
{
    private static NotificationAggregate NeedingAnOperator()
    {
        var notification = TestData.Claimed(TestData.Customer());
        notification.RequireIntervention(TestData.Owner, "template-error", TestData.T0);
        return notification;
    }

    [Fact]
    public void BeforeItsMaximumAge_NothingChanges()
    {
        var notification = NeedingAnOperator();

        Assert.False(notification.ExpireIntervention(notification.ExpiresAt.AddTicks(-1)));

        Assert.Equal((NotificationStatus.RequiresIntervention, "template-error"), (notification.Status, notification.LastErrorCode));
    }

    [Fact]
    public void PastItsMaximumAge_ItFailsWithTheExpiryCode_AndCanNoLongerBeRequeued()
    {
        var notification = NeedingAnOperator();
        var now = notification.ExpiresAt;

        Assert.True(notification.ExpireIntervention(now));

        Assert.Equal((NotificationStatus.Failed, NotificationAggregate.InterventionExpiredCode, now), (notification.Status, notification.LastErrorCode, notification.CompletedAt));
        Assert.Null(notification.NextAttemptAt);
        Assert.Null(notification.LeaseOwner);
        Assert.Throws<InvalidNotificationTransitionException>(() => notification.Requeue(now));
    }

    [Theory]
    [InlineData(NotificationStatus.Pending)]
    [InlineData(NotificationStatus.Processing)]
    [InlineData(NotificationStatus.Sent)]
    [InlineData(NotificationStatus.Failed)]
    public void OnlyANotificationWaitingForAnOperator_CanBeClosedThisWay(NotificationStatus status)
    {
        var notification = status switch
        {
            NotificationStatus.Processing => TestData.Claimed(TestData.Customer()),
            NotificationStatus.Sent => NotificationAggregate.Restore(Snapshot(status)),
            NotificationStatus.Failed => NotificationAggregate.Restore(Snapshot(status)),
            _ => TestData.Customer(),
        };

        Assert.Throws<InvalidNotificationTransitionException>(() => notification.ExpireIntervention(TestData.T0.AddYears(1)));
    }

    private static NotificationSnapshot Snapshot(NotificationStatus status)
    {
        var source = TestData.Customer();
        return new NotificationSnapshot
        {
            Id = source.Id,
            KindKey = source.Kind.Key,
            IdempotencyKey = source.IdempotencyKey,
            TemplateData = source.TemplateData.Values,
            TemplateVersion = source.TemplateVersion,
            Culture = source.Culture,
            Status = status,
            AttemptCount = 0,
            SendBudgetStart = 0,
            Deferrals = 0,
            ExpiresAt = source.ExpiresAt,
            CreatedAt = source.CreatedAt,
            SentAt = status == NotificationStatus.Sent ? TestData.T0 : null,
            CompletedAt = TestData.T0,
        };
    }
}

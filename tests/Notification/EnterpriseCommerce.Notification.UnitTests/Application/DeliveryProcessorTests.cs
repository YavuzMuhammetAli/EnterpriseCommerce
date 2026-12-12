using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Domain.Notifications;
using Microsoft.Extensions.Logging.Abstractions;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.UnitTests.Application;

internal sealed class DeliveryHarness
{
    public FakeClock Clock { get; } = new();

    public FakeWorkStore Store { get; } = new();

    public FakeOrders Orders { get; } = new();

    public FakeAddresses Addresses { get; } = new();

    public FakeDirectory Directory { get; } = new();

    public FakeProtector Protector { get; } = new();

    public FakeRenderer Renderer { get; } = new();

    public FakeSender Sender { get; } = new();

    public FakePreferenceStore Preferences { get; } = new();

    public DeliveryProcessor Processor => new(
        Store, Preferences, Clock, Orders, Addresses, Directory, Protector, Renderer, Sender, RetryPolicy.Default, new FixedJitter(), NullLogger<DeliveryProcessor>.Instance);

    /// <summary>Stores the notification, claims it at the clock's time and processes it.</summary>
    public Task<DeliveryOutcome> RunAsync(NotificationAggregate notification, CancellationToken cancellationToken)
    {
        Store.Add(notification);
        TestData.Claimed(notification, Clock.Now);
        return Processor.ProcessAsync(new ClaimedNotification(notification.Id, TestData.Owner), cancellationToken);
    }

    /// <summary>Processes a notification that is already stored: it is claimed again at <paramref name="at" />.</summary>
    public Task<DeliveryOutcome> RunAgainAsync(NotificationAggregate notification, DateTimeOffset at, CancellationToken cancellationToken)
    {
        Clock.Now = at;
        TestData.Claimed(notification, at);
        return Processor.ProcessAsync(new ClaimedNotification(notification.Id, TestData.Owner), cancellationToken);
    }

    public NotificationAggregate StoreSecurity(SecurityEmailPurpose purpose = SecurityEmailPurpose.EmailConfirmation)
    {
        var notification = TestData.Security(purpose);
        Store.Add(notification);
        Store.Contents[notification.Id] = Protector.Protect(new SecurityEmailContent("user@example.test", "https://accounts.example.test/account/confirm-email?token=abc"));
        return notification;
    }

    public NotificationAggregate Child(string subject = "owner-1") =>
        NotificationAggregate.CreateMerchantChild(TestData.MerchantParent(), subject, Guid.CreateVersion7(), TestData.T0);
}

public sealed class DeliveryProcessorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DeliveryHarness _h = new();

    [Fact]
    public async Task ACustomerNotification_IsResolved_Rendered_Sent_AndRecordedAsSent()
    {
        var notification = TestData.Customer();
        _h.Sender.OnSend = message =>
        {
            // The attempt is written and saved before the send, so a crash leaves evidence (ADR-040 section 4).
            Assert.Equal(AttemptOutcome.InFlight, Assert.Single(notification.DeliveryAttempts).Outcome);
            Assert.Equal(2, _h.Store.Saves);
            Assert.Equal(notification.Id, message.NotificationId);
        };

        var outcome = await _h.RunAsync(notification, Ct);

        Assert.Equal(DeliveryOutcome.Sent, outcome);
        Assert.Equal(NotificationStatus.Sent, notification.Status);
        Assert.Equal("customer-1", notification.RecipientSubject);
        Assert.Equal("provider-1", notification.ProviderMessageId);
        Assert.Equal(TestData.T0, notification.SentAt);
        var message = Assert.Single(_h.Sender.Messages);
        Assert.Equal("customer@example.test", message.Recipient);
        Assert.Equal(notification.Id.ToString("D"), message.MessageIdLocalPart);
        Assert.Equal(1, _h.Orders.Calls);
        Assert.Equal(["customer-1"], _h.Addresses.Subjects);
        Assert.Equal((NotificationKind.OrderConfirmed, 1, "en", (string?)null), Assert.Single(_h.Renderer.Calls));
        Assert.Equal([NotificationStatus.Processing, NotificationStatus.Processing, NotificationStatus.Sent], _h.Store.SavedStatuses);
        Assert.Equal(12, notification.DeliveryAttempts[0].DurationMs);
    }

    [Fact]
    public async Task TheDatabaseClock_SchedulesTheOutcome_NotTheLocalClock()
    {
        var notification = TestData.Customer();
        _h.Sender.Default = EmailSendResult.Transient("smtp-421", TimeSpan.FromMilliseconds(5));

        await _h.RunAsync(notification, Ct);

        Assert.Equal(TestData.T0 + TimeSpan.FromSeconds(30), notification.NextAttemptAt);
        Assert.True(_h.Clock.Reads >= 2);
    }

    [Fact]
    public async Task ATransientFailure_SchedulesARetry()
    {
        var notification = TestData.Customer();
        _h.Sender.Default = EmailSendResult.Transient("smtp-421", TimeSpan.FromMilliseconds(5));

        var outcome = await _h.RunAsync(notification, Ct);

        Assert.Equal(DeliveryOutcome.Retry, outcome);
        Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);
        Assert.Equal("smtp-421", notification.LastErrorCode);
        Assert.Equal(1, notification.Attempts);
    }

    [Fact]
    public async Task APermanentRejection_Fails()
    {
        var notification = TestData.Customer();
        _h.Sender.Default = EmailSendResult.Permanent("smtp-550", TimeSpan.FromMilliseconds(5));

        Assert.Equal(DeliveryOutcome.Failed, await _h.RunAsync(notification, Ct));
        Assert.Equal(NotificationStatus.Failed, notification.Status);
        Assert.Equal("smtp-550", notification.LastErrorCode);
    }

    [Fact]
    public async Task AConfigurationError_NeedsAnOperator()
    {
        var notification = TestData.Customer();
        _h.Sender.Default = EmailSendResult.ConfigurationError("smtp-535", TimeSpan.FromMilliseconds(5));

        Assert.Equal(DeliveryOutcome.RequiresIntervention, await _h.RunAsync(notification, Ct));
        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
    }

    [Fact]
    public async Task TwoAmbiguousOutcomes_RetryOnce_ThenNeedAnOperator()
    {
        var notification = TestData.Customer();
        _h.Sender.Default = EmailSendResult.Ambiguous("timeout-after-data", TimeSpan.FromSeconds(30));

        Assert.Equal(DeliveryOutcome.Retry, await _h.RunAsync(notification, Ct));
        Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);
        Assert.Equal("ambiguous", notification.LastErrorCode);

        var second = await _h.RunAgainAsync(notification, notification.NextAttemptAt!.Value, Ct);

        Assert.Equal(DeliveryOutcome.RequiresIntervention, second);
        Assert.Equal("ambiguous-twice", notification.LastErrorCode);
        Assert.Equal(2, _h.Sender.Messages.Count);
        Assert.Equal(_h.Sender.Messages[0].MessageIdLocalPart, _h.Sender.Messages[1].MessageIdLocalPart);
        Assert.Equal(1, _h.Orders.Calls);
    }

    [Fact]
    public async Task AnOrderOutage_DefersWithoutConsumingASendAttempt()
    {
        var notification = TestData.Customer();
        _h.Orders.Answer = OrderContextAnswer.Unavailable;

        var outcome = await _h.RunAsync(notification, Ct);

        Assert.Equal(DeliveryOutcome.Retry, outcome);
        Assert.Equal(NotificationStatus.RetryScheduled, notification.Status);
        Assert.Equal(0, notification.Attempts);
        Assert.Equal(1, notification.Deferrals);
        Assert.Equal("order-unavailable", notification.LastErrorCode);
        Assert.Empty(_h.Sender.Messages);
        Assert.Empty(_h.Addresses.Subjects);
    }

    [Fact]
    public async Task AnAddressOutage_DefersWithoutConsumingASendAttempt_AndTheSubjectIsKeptForTheNextTry()
    {
        var notification = TestData.Customer();
        _h.Addresses.Answer = AddressAnswer.Of(AddressKind.Unavailable);

        Assert.Equal(DeliveryOutcome.Retry, await _h.RunAsync(notification, Ct));
        Assert.Equal(0, notification.Attempts);
        Assert.Equal("address-unavailable", notification.LastErrorCode);
        Assert.Equal("customer-1", notification.RecipientSubject);

        _h.Addresses.Answer = AddressAnswer.Deliverable("customer@example.test");
        Assert.Equal(DeliveryOutcome.Sent, await _h.RunAgainAsync(notification, notification.NextAttemptAt!.Value, Ct));
        Assert.Equal(1, _h.Orders.Calls);
    }

    [Theory]
    [InlineData(AddressKind.Unverified)]
    [InlineData(AddressKind.Inactive)]
    [InlineData(AddressKind.NotFound)]
    public async Task AnIneligibleRecipient_IsSuppressed_AndNothingIsSent(AddressKind kind)
    {
        var notification = TestData.Customer();
        _h.Addresses.Answer = AddressAnswer.Of(kind);

        Assert.Equal(DeliveryOutcome.Suppressed, await _h.RunAsync(notification, Ct));
        Assert.Equal(NotificationStatus.Suppressed, notification.Status);
        Assert.Equal("recipient-ineligible", notification.LastErrorCode);
        Assert.Empty(_h.Sender.Messages);
        Assert.Equal(0, notification.Attempts);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public async Task ADeliverableAnswerWithoutAnAddress_IsAContractViolation(string? email)
    {
        var notification = TestData.Customer();
        _h.Addresses.Answer = new AddressAnswer(AddressKind.Deliverable, email);

        Assert.Equal(DeliveryOutcome.RequiresIntervention, await _h.RunAsync(notification, Ct));
        Assert.Equal("recipient-contract-violation", notification.LastErrorCode);
        Assert.Empty(_h.Sender.Messages);
    }

    [Fact]
    public async Task AnUnknownOrder_NeedsAnOperator()
    {
        var notification = TestData.Customer();
        _h.Orders.Answer = OrderContextAnswer.NotFound;

        Assert.Equal(DeliveryOutcome.RequiresIntervention, await _h.RunAsync(notification, Ct));
        Assert.Equal("order-not-found", notification.LastErrorCode);
        Assert.Empty(_h.Addresses.Subjects);
    }

    [Fact]
    public async Task ATenantThatDisagreesWithTheEvent_IsAContractViolation_AndNothingIsSent()
    {
        var notification = TestData.Customer();
        _h.Orders.Answer = OrderContextAnswer.Found(FakeOrders.Context(tenantId: Guid.NewGuid()));

        Assert.Equal(DeliveryOutcome.RequiresIntervention, await _h.RunAsync(notification, Ct));
        Assert.Equal(NotificationStatus.RequiresIntervention, notification.Status);
        Assert.Equal("recipient-contract-violation", notification.LastErrorCode);
        Assert.Null(notification.RecipientSubject);
        Assert.Empty(_h.Sender.Messages);
        Assert.Empty(_h.Addresses.Subjects);
    }

    [Theory]
    [InlineData("order")]
    [InlineData("blank-subject")]
    [InlineData("long-subject")]
    public async Task AnOrderAnswerThatBreaksTheContract_NeedsAnOperator(string defect)
    {
        var notification = TestData.Customer();
        _h.Orders.Answer = OrderContextAnswer.Found(defect switch
        {
            "order" => FakeOrders.Context(orderId: Guid.NewGuid()),
            "blank-subject" => FakeOrders.Context(subject: " "),
            _ => FakeOrders.Context(subject: new string('s', 129)),
        });

        Assert.Equal(DeliveryOutcome.RequiresIntervention, await _h.RunAsync(notification, Ct));
        Assert.Equal("recipient-contract-violation", notification.LastErrorCode);
    }

    [Fact]
    public async Task AnOptionalCategoryThatTheSubjectSwitchedOff_IsSuppressedBeforeTheAddressIsResolved()
    {
        var child = _h.Child("owner-1");
        _h.Preferences.Set("owner-1", NotificationCategory.MerchantOrderActivity, false);

        Assert.Equal(DeliveryOutcome.Suppressed, await _h.RunAsync(child, Ct));
        Assert.Equal("preference-disabled", child.LastErrorCode);
        Assert.Empty(_h.Addresses.Subjects);
        Assert.Empty(_h.Sender.Messages);
    }

    [Fact]
    public async Task AnOptionalCategoryOnByDefault_IsSent_AndOrderIsNotAskedForAMerchantChild()
    {
        var child = _h.Child("owner-1");

        Assert.Equal(DeliveryOutcome.Sent, await _h.RunAsync(child, Ct));
        Assert.Equal(["owner-1"], _h.Addresses.Subjects);
        Assert.Equal(0, _h.Orders.Calls);
    }

    [Fact]
    public async Task AMandatoryCategory_IsNeverCheckedAgainstPreferences()
    {
        var notification = TestData.Customer();

        await _h.RunAsync(notification, Ct);

        Assert.Equal(0, _h.Preferences.Reads);
    }

    [Fact]
    public async Task AFanOutParent_BecomesOneChildPerRecipient_AndEndsSuppressedAsFannedOut()
    {
        var parent = TestData.MerchantParent();

        var outcome = await _h.RunAsync(parent, Ct);

        Assert.Equal(DeliveryOutcome.FannedOut, outcome);
        Assert.Equal(NotificationStatus.Suppressed, parent.Status);
        Assert.Equal("fanned-out", parent.LastErrorCode);
        Assert.Equal(
            [IdempotencyKeys.MerchantChild(TestData.OrderId, "owner-1"), IdempotencyKeys.MerchantChild(TestData.OrderId, "admin-1")],
            _h.Store.Children.Select(child => child.IdempotencyKey));
        Assert.All(_h.Store.Children, child =>
        {
            Assert.Equal(NotificationStatus.Pending, child.Status);
            Assert.Equal(parent.ExpiresAt, child.ExpiresAt);
            Assert.Equal(TestData.TenantId, child.TenantId);
        });
        Assert.Empty(_h.Sender.Messages);
        Assert.Equal(1, _h.Directory.Calls);
    }

    [Fact]
    public async Task ARecipientListedTwice_GetsOneChild()
    {
        _h.Directory.Answer = MerchantRecipientsAnswer.Found([new MerchantRecipient("owner-1", MerchantRecipientRole.Owner), new MerchantRecipient("owner-1", MerchantRecipientRole.Admin)]);

        await _h.RunAsync(TestData.MerchantParent(), Ct);

        Assert.Single(_h.Store.Children);
    }

    [Fact]
    public async Task ATenantWithNoActiveOwnerOrAdmin_YieldsNoChildren()
    {
        _h.Directory.Answer = MerchantRecipientsAnswer.Found([]);
        var parent = TestData.MerchantParent();

        Assert.Equal(DeliveryOutcome.FannedOut, await _h.RunAsync(parent, Ct));
        Assert.Equal("no-recipients", parent.LastErrorCode);
        Assert.Empty(_h.Store.Children);
    }

    [Fact]
    public async Task AnInactiveTenant_SuppressesTheParent()
    {
        _h.Directory.Answer = MerchantRecipientsAnswer.TenantInactive;
        var parent = TestData.MerchantParent();

        Assert.Equal(DeliveryOutcome.Suppressed, await _h.RunAsync(parent, Ct));
        Assert.Equal("tenant-inactive", parent.LastErrorCode);
        Assert.Empty(_h.Store.Children);
    }

    [Fact]
    public async Task ADirectoryOutage_DefersTheParent()
    {
        _h.Directory.Answer = MerchantRecipientsAnswer.Unavailable;
        var parent = TestData.MerchantParent();

        Assert.Equal(DeliveryOutcome.Retry, await _h.RunAsync(parent, Ct));
        Assert.Equal(NotificationStatus.RetryScheduled, parent.Status);
        Assert.Equal("recipients-unavailable", parent.LastErrorCode);
        Assert.Empty(_h.Store.Children);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a:b")]
    [InlineData("tab\there")]
    public async Task ARecipientThatCouldForgeAKey_IsAContractViolation_AndCreatesNoChildren(string subject)
    {
        _h.Directory.Answer = MerchantRecipientsAnswer.Found([new MerchantRecipient("owner-1", MerchantRecipientRole.Owner), new MerchantRecipient(subject, MerchantRecipientRole.Admin)]);
        var parent = TestData.MerchantParent();

        Assert.Equal(DeliveryOutcome.RequiresIntervention, await _h.RunAsync(parent, Ct));
        Assert.Empty(_h.Store.Children);
    }

    [Fact]
    public async Task ASecurityEmail_UsesItsEncryptedContent_AndNeitherOrderNorIdentityNorPreferences()
    {
        var notification = _h.StoreSecurity();
        TestData.Claimed(notification, _h.Clock.Now);

        var outcome = await _h.Processor.ProcessAsync(new ClaimedNotification(notification.Id, TestData.Owner), Ct);

        Assert.Equal(DeliveryOutcome.Sent, outcome);
        var message = Assert.Single(_h.Sender.Messages);
        Assert.Equal("user@example.test", message.Recipient);
        Assert.Equal("https://accounts.example.test/account/confirm-email?token=abc", Assert.Single(_h.Renderer.Calls).Link);
        Assert.Equal(0, _h.Orders.Calls);
        Assert.Empty(_h.Addresses.Subjects);
        Assert.Equal(0, _h.Preferences.Reads);
        Assert.Null(notification.RecipientSubject);
    }

    [Fact]
    public async Task ASecurityEmailWhoseContentIsGone_Fails_AsContentUnavailable()
    {
        var notification = TestData.Security();
        Assert.Equal(DeliveryOutcome.Failed, await _h.RunAsync(notification, Ct));
        Assert.Equal("content-unavailable", notification.LastErrorCode);
        Assert.Empty(_h.Sender.Messages);
    }

    [Fact]
    public async Task ASecurityEmailWhoseContentCannotBeDecrypted_Fails_AsContentUnavailable()
    {
        var notification = _h.StoreSecurity();
        _h.Protector.FailToUnprotect = true;
        TestData.Claimed(notification, _h.Clock.Now);

        Assert.Equal(DeliveryOutcome.Failed, await _h.Processor.ProcessAsync(new ClaimedNotification(notification.Id, TestData.Owner), Ct));
        Assert.Equal("content-unavailable", notification.LastErrorCode);
        Assert.Empty(_h.Sender.Messages);
    }

    [Fact]
    public async Task ASecurityEmailPastItsMaxAge_Fails_BeforeItsContentIsRead()
    {
        var notification = _h.StoreSecurity(SecurityEmailPurpose.Reset);
        _h.Clock.Now = TestData.T0.AddHours(1);
        TestData.Claimed(notification, _h.Clock.Now);

        Assert.Equal(DeliveryOutcome.Failed, await _h.Processor.ProcessAsync(new ClaimedNotification(notification.Id, TestData.Owner), Ct));
        Assert.Equal("max-age", notification.LastErrorCode);
        Assert.Empty(_h.Sender.Messages);
    }

    [Fact]
    public async Task ANotificationPastItsMaxAge_Fails_WithoutCallingAnyDependency()
    {
        var notification = TestData.Customer();
        _h.Clock.Now = TestData.T0.AddHours(24);

        Assert.Equal(DeliveryOutcome.Failed, await _h.RunAsync(notification, Ct));
        Assert.Equal("max-age", notification.LastErrorCode);
        Assert.Equal(0, _h.Orders.Calls);
        Assert.Empty(_h.Sender.Messages);
    }

    [Fact]
    public async Task ANotificationThatKeepsDeferringPastItsMaxAge_EndsFailed()
    {
        var notification = TestData.Customer();
        _h.Orders.Answer = OrderContextAnswer.Unavailable;
        Assert.Equal(DeliveryOutcome.Retry, await _h.RunAsync(notification, Ct));

        Assert.Equal(DeliveryOutcome.Failed, await _h.RunAgainAsync(notification, TestData.T0.AddHours(25), Ct));
        Assert.Equal("max-age", notification.LastErrorCode);
    }

    [Fact]
    public async Task ATemplateThatCannotBeRendered_NeedsAnOperator_AndNothingIsAttempted()
    {
        var notification = TestData.Customer();
        _h.Renderer.Throws = true;

        Assert.Equal(DeliveryOutcome.RequiresIntervention, await _h.RunAsync(notification, Ct));
        Assert.Equal("template-error", notification.LastErrorCode);
        Assert.Equal(0, notification.Attempts);
        Assert.Empty(_h.Sender.Messages);
    }

    [Fact]
    public async Task ALostLeaseAtTheStartOfTheAttempt_SendsNothing()
    {
        var notification = TestData.Customer();
        _h.Store.LeaseLost = true;

        Assert.Equal(DeliveryOutcome.Discarded, await _h.RunAsync(notification, Ct));
        Assert.Empty(_h.Sender.Messages);
    }

    [Fact]
    public async Task ALostLeaseAfterTheSend_DiscardsTheResult()
    {
        var notification = TestData.Customer();
        _h.Sender.OnSend = _ => _h.Store.LeaseLost = true;

        Assert.Equal(DeliveryOutcome.Discarded, await _h.RunAsync(notification, Ct));
        Assert.Single(_h.Sender.Messages);
    }

    [Fact]
    public async Task ANotificationThatIsNotThisWorkers_IsDiscarded()
    {
        var notification = _h.Store.Add(TestData.Customer());
        TestData.Claimed(notification);

        Assert.Equal(DeliveryOutcome.Discarded, await _h.Processor.ProcessAsync(new ClaimedNotification(notification.Id, "worker-b"), Ct));
        Assert.Equal(DeliveryOutcome.Discarded, await _h.Processor.ProcessAsync(new ClaimedNotification(Guid.NewGuid(), TestData.Owner), Ct));
        Assert.Equal(0, _h.Store.Saves);
    }

    [Fact]
    public async Task AnAlreadyFinishedNotification_IsDiscarded()
    {
        var notification = _h.Store.Add(TestData.Customer());
        TestData.Claimed(notification);
        notification.Suppress(TestData.Owner, "preference-disabled", TestData.T0);

        Assert.Equal(DeliveryOutcome.Discarded, await _h.Processor.ProcessAsync(new ClaimedNotification(notification.Id, TestData.Owner), Ct));
    }

    [Fact]
    public async Task ASenderThatThrows_IsTreatedAsAmbiguous()
    {
        var notification = TestData.Customer();
        _h.Sender.Throw = new InvalidOperationException("boom");

        Assert.Equal(DeliveryOutcome.Retry, await _h.RunAsync(notification, Ct));
        var attempt = Assert.Single(notification.DeliveryAttempts);
        Assert.Equal(AttemptOutcome.Ambiguous, attempt.Outcome);
        Assert.Equal("sender-exception", attempt.ErrorCode);
    }

    [Fact]
    public async Task ACancelledSend_Propagates_AndLeavesTheAttemptInFlightForLeaseRecovery()
    {
        var notification = TestData.Customer();
        _h.Sender.Throw = new OperationCanceledException();

        await Assert.ThrowsAsync<OperationCanceledException>(() => _h.RunAsync(notification, Ct));

        Assert.Equal(NotificationStatus.Processing, notification.Status);
        Assert.Equal(AttemptOutcome.InFlight, Assert.Single(notification.DeliveryAttempts).Outcome);
    }

    [Fact]
    public async Task AProviderCodeAndMessageId_AreBoundedBeforeTheyAreStored()
    {
        var notification = TestData.Customer();
        _h.Sender.Enqueue(new EmailSendResult(AttemptOutcome.Transient, "SMTP 421 Try Later!", null, TimeSpan.FromMilliseconds(5)));
        await _h.RunAsync(notification, Ct);
        Assert.Equal("smtp-421-try-later-", notification.LastErrorCode);

        var other = TestData.Customer();
        _h.Sender.Enqueue(new EmailSendResult(AttemptOutcome.Accepted, null, new string('p', 400), TimeSpan.FromMilliseconds(5)));
        await _h.RunAsync(other, Ct);
        Assert.Equal(256, other.ProviderMessageId!.Length);
    }

    [Fact]
    public async Task AnInvalidSenderResult_IsTreatedAsAmbiguous()
    {
        var notification = TestData.Customer();
        _h.Sender.Enqueue(new EmailSendResult(AttemptOutcome.InFlight, null, null, TimeSpan.Zero));

        Assert.Equal(DeliveryOutcome.Retry, await _h.RunAsync(notification, Ct));
        Assert.Equal("sender-invalid-result", notification.DeliveryAttempts[0].ErrorCode);
    }

    [Fact]
    public async Task AfterAnOperatorRequeueWithTheAttemptsSpent_ItSendsWithAFreshBudget()
    {
        var (notification, now) = Domain.NotificationAttemptTests.SpendTheBudget();
        _h.Store.Add(notification);
        notification.Requeue(now);

        Assert.Equal(DeliveryOutcome.Sent, await _h.RunAgainAsync(notification, now, Ct));
        Assert.Single(_h.Sender.Messages);
        Assert.Equal(9, notification.DeliveryAttempts[^1].Number);
    }

    [Fact]
    public async Task TheMessageNeverPrintsItsAddress()
    {
        var notification = TestData.Customer();
        await _h.RunAsync(notification, Ct);

        var message = Assert.Single(_h.Sender.Messages);
        Assert.DoesNotContain("customer@example.test", message.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("customer@example.test", new SecurityEmailContent("customer@example.test", "https://x.test/p?token=t").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("customer@example.test", AddressAnswer.Deliverable("customer@example.test").ToString(), StringComparison.Ordinal);
    }
}

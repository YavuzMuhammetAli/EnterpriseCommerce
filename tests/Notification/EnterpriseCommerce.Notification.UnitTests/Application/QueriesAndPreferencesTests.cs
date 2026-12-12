using EnterpriseCommerce.Notification.Application.Common;
using EnterpriseCommerce.Notification.Application.Notifications;
using EnterpriseCommerce.Notification.Application.Preferences;
using EnterpriseCommerce.Notification.Domain.Notifications;
using NotificationAggregate = EnterpriseCommerce.Notification.Domain.Notifications.Notification;

namespace EnterpriseCommerce.Notification.UnitTests.Application;

public sealed class NotificationQueriesTests
{
    private readonly FakeQueryStore _store = new();

    private NotificationQueries Queries => new(_store);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A customer notification of <paramref name="subject" />, created <paramref name="minutes" /> after T0.</summary>
    private NotificationAggregate Add(string subject, int minutes, NotificationKind? kind = null)
    {
        var notification = TestData.Customer(kind, TestData.T0.AddMinutes(minutes));
        TestData.Claimed(notification, TestData.T0.AddMinutes(minutes));
        notification.AssignRecipientSubject(TestData.Owner, subject);
        _store.Rows.Add(notification);
        return notification;
    }

    [Fact]
    public async Task TheHistory_ListsOnlyTheSubjectsOwnNotifications_NewestFirst()
    {
        var oldest = Add("customer-1", 0);
        var newest = Add("customer-1", 10);
        Add("customer-2", 5);

        var result = await Queries.ListAsync("customer-1", null, null, Ct);

        Assert.Equal(QueryStatus.Ok, result.Status);
        Assert.Equal([newest.Id, oldest.Id], result.Value!.Items.Select(item => item.Id));
        Assert.Equal(2, result.Value.TotalCount);
        Assert.Equal(1, result.Value.PageNumber);
        Assert.Equal(20, result.Value.PageSize);
    }

    [Fact]
    public async Task AViewShowsKindStatusReferenceAndTimesOnly()
    {
        var notification = Add("customer-1", 0);
        notification.StartAttempt(TestData.Owner, TestData.T0, RetryPolicy.Default);
        notification.RecordOutcome(TestData.Owner, new AttemptResult(AttemptOutcome.Accepted, null, "provider-secret-id", 5), TestData.T0.AddSeconds(3), RetryPolicy.Default, TestData.NoJitter);

        var view = Assert.Single((await Queries.ListAsync("customer-1", null, null, Ct)).Value!.Items);

        Assert.Equal(new NotificationView(notification.Id, "order-confirmed", "Sent", TestData.OrderNumber, TestData.T0, TestData.T0.AddSeconds(3)), view);
        Assert.Equal(["Id", "Kind", "Status", "Reference", "CreatedAt", "SentAt"], typeof(NotificationView).GetProperties().Select(property => property.Name));
    }

    [Fact]
    public async Task APendingNotification_HasNoSentAt()
    {
        Add("customer-1", 0);

        Assert.Null(Assert.Single((await Queries.ListAsync("customer-1", null, null, Ct)).Value!.Items).SentAt);
    }

    [Fact]
    public async Task APageOfTheHistory_IsCutAtTheRequestedSize()
    {
        for (var i = 0; i < 5; i++)
        {
            Add("customer-1", i);
        }

        var second = (await Queries.ListAsync("customer-1", 2, 2, Ct)).Value!;

        Assert.Equal(2, second.Items.Count);
        Assert.Equal(5, second.TotalCount);
        Assert.Equal(2, second.PageNumber);
        Assert.Equal(2, second.PageSize);
        Assert.Equal(2, _store.LastPage!.Skip);
    }

    [Theory]
    [InlineData(0, null, "page")]
    [InlineData(-1, null, "page")]
    [InlineData(null, 0, "pageSize")]
    [InlineData(null, 101, "pageSize")]
    [InlineData(null, -5, "pageSize")]
    public async Task APageOutsideTheBounds_IsInvalid_AndTheStoreIsNotAsked(int? page, int? pageSize, string member)
    {
        var result = await Queries.ListAsync("customer-1", page, pageSize, Ct);

        Assert.Equal(QueryStatus.Invalid, result.Status);
        Assert.Contains(member, result.Errors!.Keys);
        Assert.Null(_store.LastPage);
    }

    [Fact]
    public async Task TheBounds_AreTwentyByDefaultAndOneHundredAtMost()
    {
        Add("customer-1", 0);

        await Queries.ListAsync("customer-1", null, null, Ct);
        Assert.Equal(20, _store.LastPage!.PageSize);

        await Queries.ListAsync("customer-1", 1, 100, Ct);
        Assert.Equal(100, _store.LastPage!.PageSize);
    }

    [Fact]
    public async Task ADefectiveStoreThatIgnoresTheSubject_CannotLeakAnotherSubjectsNotification()
    {
        var mine = Add("customer-1", 0);
        var theirs = Add("customer-2", 1);
        _store.IgnoreSubject = true;

        var list = (await Queries.ListAsync("customer-1", null, null, Ct)).Value!;

        Assert.Equal([mine.Id], list.Items.Select(item => item.Id));
        Assert.Equal(QueryStatus.NotFound, (await Queries.GetAsync("customer-1", theirs.Id, Ct)).Status);
    }

    [Fact]
    public async Task OneNotification_IsReadByItsOwner()
    {
        var notification = Add("customer-1", 0);

        var result = await Queries.GetAsync("customer-1", notification.Id, Ct);

        Assert.Equal(QueryStatus.Ok, result.Status);
        Assert.Equal(notification.Id, result.Value!.Id);
    }

    [Fact]
    public async Task AnotherSubjectsNotification_AndAnUnknownOne_AreBothNotFound()
    {
        var notification = Add("customer-1", 0);

        Assert.Equal(QueryStatus.NotFound, (await Queries.GetAsync("customer-2", notification.Id, Ct)).Status);
        Assert.Equal(QueryStatus.NotFound, (await Queries.GetAsync("customer-1", Guid.NewGuid(), Ct)).Status);
        Assert.Equal(QueryStatus.NotFound, (await Queries.GetAsync("customer-1", Guid.Empty, Ct)).Status);
    }

    [Fact]
    public async Task ASecurityEmail_IsNeverInAHistory_EvenIfAStoreReturnsIt()
    {
        _store.IgnoreSubject = true;
        var security = TestData.Security();
        _store.Rows.Add(security);

        Assert.Empty((await Queries.ListAsync("customer-1", null, null, Ct)).Value!.Items);
        Assert.Equal(QueryStatus.NotFound, (await Queries.GetAsync("customer-1", security.Id, Ct)).Status);
    }

    [Fact]
    public async Task ANotificationWhoseSubjectIsNotKnownYet_IsNotInAnyHistory()
    {
        _store.IgnoreSubject = true;
        _store.Rows.Add(TestData.Customer());

        Assert.Empty((await Queries.ListAsync("customer-1", null, null, Ct)).Value!.Items);
    }

    [Fact]
    public async Task ABlankSubject_IsAProgrammingError_NotAnEmptyAnswer()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Queries.ListAsync(" ", null, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Queries.GetAsync(string.Empty, Guid.NewGuid(), Ct));
    }
}

public sealed class PreferenceCommandsTests
{
    private readonly FakePreferenceStore _store = new();

    private PreferenceCommands Commands => new(_store);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<PreferenceResult> UpdateAsync(string category, bool? enabled, EntityTagPrecondition precondition, string subject = "sub-1") =>
        Commands.UpdateAsync(subject, category, enabled, precondition, "corr-1", Ct);

    [Fact]
    public async Task ASubjectWithNoPreferences_SeesEveryCategory_WithTheMandatoryFlags_AndAStableVersion()
    {
        var view = await Commands.GetAsync("sub-1", Ct);

        Assert.Equal(0, view.Version);
        Assert.Equal(
            [
                new CategoryPreferenceView("Security", true, true),
                new CategoryPreferenceView("OrderUpdates", true, true),
                new CategoryPreferenceView("MerchantOrderActivity", false, true),
            ],
            view.Categories);
        Assert.Equal(view.Version, (await Commands.GetAsync("sub-1", Ct)).Version);
    }

    [Fact]
    public async Task SwitchingOffTheOptionalCategory_IsApplied_Audited_AndMovesTheVersion()
    {
        var result = await UpdateAsync("MerchantOrderActivity", false, EntityTagPrecondition.ForVersion(0));

        Assert.Equal(PreferenceStatus.Ok, result.Status);
        Assert.Equal(1, result.Value!.Version);
        Assert.False(result.Value.Categories.Single(c => c.Category == "MerchantOrderActivity").Enabled);
        var change = Assert.Single(_store.Audit);
        Assert.Equal("sub-1", change.Subject);
        Assert.Equal(NotificationCategory.MerchantOrderActivity, change.Category);
        Assert.True(change.OldValue);
        Assert.False(change.NewValue);
        Assert.Equal("corr-1", change.CorrelationId);
        Assert.False((await Commands.GetAsync("sub-1", Ct)).Categories[2].Enabled);
    }

    [Fact]
    public async Task SwitchingItBackOn_IsAuditedAsASecondChange()
    {
        await UpdateAsync("MerchantOrderActivity", false, EntityTagPrecondition.ForVersion(0));
        var result = await UpdateAsync("MerchantOrderActivity", true, EntityTagPrecondition.ForVersion(1));

        Assert.Equal(PreferenceStatus.Ok, result.Status);
        Assert.Equal(2, result.Value!.Version);
        Assert.Equal([(true, false), (false, true)], _store.Audit.Select(change => (change.OldValue, change.NewValue)));
    }

    [Fact]
    public async Task AChangeToTheValueThatAlreadyHolds_IsANoOp_WithNoAuditAndTheSameVersion()
    {
        var result = await UpdateAsync("MerchantOrderActivity", true, EntityTagPrecondition.ForVersion(0));

        Assert.Equal(PreferenceStatus.Ok, result.Status);
        Assert.Equal(0, result.Value!.Version);
        Assert.Empty(_store.Audit);
    }

    [Theory]
    [InlineData("Security", true)]
    [InlineData("Security", false)]
    [InlineData("OrderUpdates", false)]
    [InlineData("OrderUpdates", true)]
    public async Task AMandatoryCategory_IsRefused_WhateverTheValue_AndNothingIsWritten(string category, bool enabled)
    {
        var result = await UpdateAsync(category, enabled, EntityTagPrecondition.ForVersion(0));

        Assert.Equal(PreferenceStatus.Mandatory, result.Status);
        Assert.Empty(_store.Audit);
    }

    [Theory]
    [InlineData("Marketing")]
    [InlineData("merchantorderactivity")]
    [InlineData("")]
    [InlineData(null)]
    public async Task AnUnknownCategory_IsNotFound(string? category) =>
        Assert.Equal(PreferenceStatus.CategoryNotFound, (await UpdateAsync(category!, true, EntityTagPrecondition.ForVersion(0))).Status);

    [Fact]
    public async Task AMissingValue_IsInvalid() =>
        Assert.Equal(PreferenceStatus.Invalid, (await UpdateAsync("MerchantOrderActivity", null, EntityTagPrecondition.ForVersion(0))).Status);

    [Fact]
    public async Task WithoutIfMatch_TheChangeIsRefusedWith428()
    {
        var result = await UpdateAsync("MerchantOrderActivity", false, EntityTagPrecondition.Missing);

        Assert.Equal(PreferenceStatus.PreconditionRequired, result.Status);
        Assert.Empty(_store.Audit);
    }

    [Fact]
    public async Task AMalformedTag_IsRefusedWith412()
    {
        var result = await UpdateAsync("MerchantOrderActivity", false, EntityTagPrecondition.Malformed);

        Assert.Equal(PreferenceStatus.PreconditionFailed, result.Status);
        Assert.Empty(_store.Audit);
    }

    [Fact]
    public async Task AStaleTag_IsRefusedWith412_AndChangesNothing()
    {
        await UpdateAsync("MerchantOrderActivity", false, EntityTagPrecondition.ForVersion(0));

        var result = await UpdateAsync("MerchantOrderActivity", true, EntityTagPrecondition.ForVersion(0));

        Assert.Equal(PreferenceStatus.PreconditionFailed, result.Status);
        Assert.Single(_store.Audit);
        Assert.False((await Commands.GetAsync("sub-1", Ct)).Categories[2].Enabled);
    }

    [Fact]
    public async Task TheOrderOfChecks_IsTheContractsOwn()
    {
        // An unknown category beats everything; a missing value beats the mandatory rule; the mandatory rule beats the precondition.
        Assert.Equal(PreferenceStatus.CategoryNotFound, (await UpdateAsync("Nope", null, EntityTagPrecondition.Missing)).Status);
        Assert.Equal(PreferenceStatus.Invalid, (await UpdateAsync("Security", null, EntityTagPrecondition.Missing)).Status);
        Assert.Equal(PreferenceStatus.Mandatory, (await UpdateAsync("Security", false, EntityTagPrecondition.Missing)).Status);
        Assert.Equal(PreferenceStatus.PreconditionRequired, (await UpdateAsync("MerchantOrderActivity", false, EntityTagPrecondition.Missing)).Status);
    }

    [Fact]
    public async Task TwoSubjects_HaveSeparatePreferencesAndVersions()
    {
        await UpdateAsync("MerchantOrderActivity", false, EntityTagPrecondition.ForVersion(0), "sub-1");

        var other = await Commands.GetAsync("sub-2", Ct);

        Assert.Equal(0, other.Version);
        Assert.True(other.Categories[2].Enabled);
    }

    [Fact]
    public async Task ABlankSubject_IsAProgrammingError()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Commands.GetAsync(" ", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => UpdateAsync("MerchantOrderActivity", false, EntityTagPrecondition.ForVersion(0), string.Empty));
    }
}

using EnterpriseCommerce.Notification.Application.Events;
using EnterpriseCommerce.Notification.Domain.Notifications;

namespace EnterpriseCommerce.Notification.UnitTests.Application;

public sealed class NotificationStagerTests
{
    private static readonly DateTimeOffset Now = TestData.T0.AddMinutes(1);

    private readonly NotificationStager _stager = new(new EventStagingSettings());

    private static FactEnvelope Envelope(DateTimeOffset? occurredAt = null, Guid? tenantId = null, bool noTenant = false) =>
        new(TestData.EventId, occurredAt ?? TestData.T0, noTenant ? null : tenantId ?? TestData.TenantId, "corr-1");

    [Fact]
    public void OrderConfirmed_StagesTheCustomerEmail_AndTheMerchantFanOutParent()
    {
        var result = _stager.Stage(new OrderConfirmedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, 59.9m, "EUR"), Now);

        Assert.Equal(StagingKind.Staged, result.Kind);
        Assert.Equal(["order-confirmed", "merchant-order-received"], result.Notifications.Select(n => n.Kind.Key));

        var customer = result.Notifications[0];
        Assert.Equal($"order-confirmed:{TestData.OrderId:D}", customer.IdempotencyKey);
        Assert.Equal(NotificationStatus.Pending, customer.Status);
        Assert.Equal("59.90", customer.TemplateData.Values[TemplateKeys.Total]);
        Assert.Equal("EUR", customer.TemplateData.Values[TemplateKeys.Currency]);
        Assert.Equal(TestData.OrderNumber, customer.Reference);
        Assert.Null(customer.RecipientSubject);

        var parent = result.Notifications[1];
        Assert.Equal($"merchant-order-received:{TestData.OrderId:D}", parent.IdempotencyKey);
        Assert.True(parent.IsFanOutParent);
        Assert.Equal(NotificationCategory.MerchantOrderActivity, parent.Category);
    }

    [Fact]
    public void EveryStagedRow_CarriesTheTenantTheOrderTheSourceEventAndTheTracing()
    {
        var result = _stager.Stage(new OrderConfirmedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, 10m, "EUR"), Now);

        Assert.All(result.Notifications, row =>
        {
            Assert.Equal(TestData.TenantId, row.TenantId);
            Assert.Equal(TestData.OrderId, row.OrderId);
            Assert.Equal(TestData.EventId, row.SourceEventId);
            Assert.Equal("corr-1", row.CorrelationId);
            Assert.Equal(TestData.EventId.ToString("D"), row.CausationId);
            Assert.Equal("en", row.Culture);
            Assert.Equal(Now, row.CreatedAt);
        });
    }

    [Fact]
    public void OrderExpired_StagesTheCustomerEmail()
    {
        var result = _stager.Stage(new OrderExpiredFact(Envelope(), TestData.OrderId, TestData.OrderNumber), Now);

        var row = Assert.Single(result.Notifications);
        Assert.Equal("order-expired", row.Kind.Key);
        Assert.Equal([TemplateKeys.OrderNumber], row.TemplateData.Values.Keys);
    }

    [Fact]
    public void ADeclinedPayment_StagesThePaymentDeclinedEmail()
    {
        var result = _stager.Stage(new PaymentFailedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, "Declined"), Now);

        Assert.Equal("payment-declined", Assert.Single(result.Notifications).Kind.Key);
    }

    [Theory]
    [InlineData("PaymentWindowElapsed")]
    [InlineData("OrderClosed")]
    public void AFailureThatOrderExpiredCovers_StagesNothing(string reason)
    {
        var result = _stager.Stage(new PaymentFailedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, reason), Now);

        Assert.Equal(StagingKind.NotApplicable, result.Kind);
        Assert.Empty(result.Notifications);
    }

    [Theory]
    [InlineData("InsufficientFunds")]
    [InlineData("declined")]
    [InlineData("")]
    public void AnUnknownReason_FailsClosed_NoEmail_AndIsReportedForAWarning(string reason)
    {
        var result = _stager.Stage(new PaymentFailedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, reason), Now);

        Assert.Equal(StagingKind.UnknownValue, result.Kind);
        Assert.Equal("reason", result.Detail);
        Assert.Empty(result.Notifications);
    }

    [Fact]
    public void AMissingReason_IsAnInvalidFact() =>
        Assert.Equal(StagingKind.Invalid, _stager.Stage(new PaymentFailedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, null), Now).Kind);

    [Fact]
    public void ShipmentDispatched_CarriesTheCarrierAndTheTracking_WhenThereIsOne()
    {
        var result = _stager.Stage(new ShipmentDispatchedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, "Parcel Express", "TRACK-1"), Now);

        var row = Assert.Single(result.Notifications);
        Assert.Equal("shipment-dispatched", row.Kind.Key);
        Assert.Equal("Parcel Express", row.TemplateData.Values[TemplateKeys.CarrierName]);
        Assert.Equal("TRACK-1", row.TemplateData.Values[TemplateKeys.TrackingReference]);
    }

    [Fact]
    public void ShipmentDispatchedWithoutATrackingReference_StagesWithoutOne()
    {
        var result = _stager.Stage(new ShipmentDispatchedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, "Parcel Express", null), Now);

        Assert.False(Assert.Single(result.Notifications).TemplateData.Values.ContainsKey(TemplateKeys.TrackingReference));
    }

    [Theory]
    [InlineData(null, "TRACK-1")]
    [InlineData("<b>carrier</b>", null)]
    [InlineData("Parcel Express", "TRACK 1")]
    public void ShipmentDataThatBreaksTheLimits_IsAnInvalidFact(string? carrier, string? tracking) =>
        Assert.Equal(StagingKind.Invalid, _stager.Stage(new ShipmentDispatchedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, carrier, tracking), Now).Kind);

    [Fact]
    public void FulfillmentDeliveredAndCancelled_StageTheirEmails()
    {
        Assert.Equal(
            "order-delivered",
            Assert.Single(_stager.Stage(new FulfillmentDeliveredFact(Envelope(), TestData.OrderId, TestData.OrderNumber), Now).Notifications).Kind.Key);
        Assert.Equal(
            "fulfillment-cancelled",
            Assert.Single(_stager.Stage(new FulfillmentCancelledFact(Envelope(), TestData.OrderId, TestData.OrderNumber), Now).Notifications).Kind.Key);
    }

    [Fact]
    public void AStaleFact_IsStagedSuppressed_WithTheStaleFactCode_ForEveryRow()
    {
        var old = Envelope(occurredAt: Now.AddHours(-73));

        var result = _stager.Stage(new OrderConfirmedFact(old, TestData.OrderId, TestData.OrderNumber, 10m, "EUR"), Now);

        Assert.Equal(StagingKind.Staged, result.Kind);
        Assert.Equal(2, result.Notifications.Count);
        Assert.All(result.Notifications, row =>
        {
            Assert.Equal(NotificationStatus.Suppressed, row.Status);
            Assert.Equal("stale-fact", row.LastErrorCode);
            Assert.Null(row.SentAt);
        });
    }

    [Fact]
    public void AFactOfExactlyTheLimit_IsNotStale() =>
        Assert.Equal(
            NotificationStatus.Pending,
            Assert.Single(_stager.Stage(new OrderExpiredFact(Envelope(occurredAt: Now.AddHours(-72)), TestData.OrderId, TestData.OrderNumber), Now).Notifications).Status);

    [Fact]
    public void TheLimit_IsASetting()
    {
        var strict = new NotificationStager(new EventStagingSettings { MaxFactAge = TimeSpan.FromMinutes(5) });

        var row = Assert.Single(strict.Stage(new OrderExpiredFact(Envelope(occurredAt: Now.AddMinutes(-6)), TestData.OrderId, TestData.OrderNumber), Now).Notifications);

        Assert.Equal(NotificationStatus.Suppressed, row.Status);
    }

    [Fact]
    public void AStaleFactThatSendsNothingAnyway_StagesNothing() =>
        Assert.Equal(
            StagingKind.NotApplicable,
            _stager.Stage(new PaymentFailedFact(Envelope(occurredAt: Now.AddDays(-9)), TestData.OrderId, TestData.OrderNumber, "OrderClosed"), Now).Kind);

    [Fact]
    public void TheCultureSetting_IsRecordedOnTheRows()
    {
        var turkish = new NotificationStager(new EventStagingSettings { DefaultCulture = "tr" });

        Assert.Equal("tr", Assert.Single(turkish.Stage(new OrderExpiredFact(Envelope(), TestData.OrderId, TestData.OrderNumber), Now).Notifications).Culture);
    }

    [Fact]
    public void AFactWithoutATenant_IsInvalid_SoTheConsumerDeadLettersIt()
    {
        var result = _stager.Stage(new OrderExpiredFact(Envelope(noTenant: true), TestData.OrderId, TestData.OrderNumber), Now);

        Assert.Equal(StagingKind.Invalid, result.Kind);
        Assert.Equal("tenantId", result.Detail);
        Assert.Empty(result.Notifications);
    }

    [Theory]
    [InlineData("EC-1")]
    [InlineData("")]
    [InlineData("not-an-order")]
    public void AMalformedOrderNumber_IsInvalid(string orderNumber) =>
        Assert.Equal(StagingKind.Invalid, _stager.Stage(new OrderExpiredFact(Envelope(), TestData.OrderId, orderNumber), Now).Kind);

    [Fact]
    public void AnEmptyOrderOrEvent_IsInvalid()
    {
        Assert.Equal(StagingKind.Invalid, _stager.Stage(new OrderExpiredFact(Envelope(), Guid.Empty, TestData.OrderNumber), Now).Kind);
        Assert.Equal(
            StagingKind.Invalid,
            _stager.Stage(new OrderExpiredFact(new FactEnvelope(Guid.Empty, TestData.T0, TestData.TenantId, null), TestData.OrderId, TestData.OrderNumber), Now).Kind);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10.005)]
    public void AnAmountThatIsNotExactTwoDecimals_IsInvalid(double amount) =>
        Assert.Equal(StagingKind.Invalid, _stager.Stage(new OrderConfirmedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, (decimal)amount, "EUR"), Now).Kind);

    [Fact]
    public void AnUnknownCurrency_IsInvalid() =>
        Assert.Equal(StagingKind.Invalid, _stager.Stage(new OrderConfirmedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, 10m, "Euro"), Now).Kind);

    [Fact]
    public void TheMerchantParent_NeverCarriesAnythingButTheOrderFacts()
    {
        var parent = _stager.Stage(new OrderConfirmedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, 10m, "EUR"), Now).Notifications[1];

        Assert.True(new HashSet<string> { TemplateKeys.OrderNumber, TemplateKeys.Total, TemplateKeys.Currency }.SetEquals(parent.TemplateData.Values.Keys));
    }

    [Fact]
    public void TheSameFactStagedTwice_YieldsTheSameKeys()
    {
        var fact = new OrderConfirmedFact(Envelope(), TestData.OrderId, TestData.OrderNumber, 10m, "EUR");

        Assert.Equal(_stager.Stage(fact, Now).Notifications.Select(n => n.IdempotencyKey), _stager.Stage(fact, Now.AddHours(1)).Notifications.Select(n => n.IdempotencyKey));
    }
}

public sealed class EventNotificationRecorderTests
{
    private readonly FakeStagingStore _store = new();

    private EventNotificationRecorder Recorder => new(new NotificationStager(new EventStagingSettings()), _store);

    private static OrderConfirmedFact Fact() =>
        new(new FactEnvelope(TestData.EventId, TestData.T0, TestData.TenantId, "corr-1"), TestData.OrderId, TestData.OrderNumber, 10m, "EUR");

    [Fact]
    public async Task TheRowsOfAFact_AreInsertedOnce()
    {
        var result = await Recorder.RecordAsync(Fact(), TestData.T0, TestContext.Current.CancellationToken);

        Assert.Equal(new RecordResult(StagingKind.Staged, 2, 0, null), result);
        Assert.Equal(2, _store.Rows.Count);
    }

    [Fact]
    public async Task ARepeatedFact_IsANoOp_BecauseTheKeysExist()
    {
        await Recorder.RecordAsync(Fact(), TestData.T0, TestContext.Current.CancellationToken);

        var again = await Recorder.RecordAsync(Fact(), TestData.T0.AddDays(10), TestContext.Current.CancellationToken);

        Assert.Equal(new RecordResult(StagingKind.Staged, 0, 2, null), again);
        Assert.Equal(2, _store.Rows.Count);
    }

    [Fact]
    public async Task AFactThatStagesNothing_InsertsNothing()
    {
        var result = await Recorder.RecordAsync(
            new PaymentFailedFact(new FactEnvelope(TestData.EventId, TestData.T0, TestData.TenantId, null), TestData.OrderId, TestData.OrderNumber, "Mystery"),
            TestData.T0,
            TestContext.Current.CancellationToken);

        Assert.Equal(StagingKind.UnknownValue, result.Kind);
        Assert.Empty(_store.Rows);
    }
}

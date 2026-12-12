using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Domain.Preferences;

namespace EnterpriseCommerce.Notification.UnitTests.Domain;

public sealed class RetryPolicyTests
{
    private static readonly RetryPolicy Policy = RetryPolicy.Default;

    [Theory]
    [InlineData(0, 30)]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [InlineData(3, 240)]
    [InlineData(4, 480)]
    [InlineData(5, 960)]
    public void WithoutJitter_TheDelayDoublesFromThirtySeconds(int deferrals, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), Policy.NextDelay(deferrals, new FixedJitter(0.5)));

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(40)]
    [InlineData(int.MaxValue)]
    public void TheDelay_IsCappedAtThirtyMinutes_AndNeverOverflows(int deferrals)
    {
        Assert.Equal(TimeSpan.FromMinutes(30), Policy.NextDelay(deferrals, new FixedJitter(0.5)));
        Assert.Equal(TimeSpan.FromMinutes(30), Policy.NextDelay(deferrals, new FixedJitter(1)));
        Assert.True(Policy.NextDelay(deferrals, new FixedJitter(0)) <= TimeSpan.FromMinutes(30));
    }

    [Theory]
    [InlineData(0, 24, 36)]
    [InlineData(1, 48, 72)]
    [InlineData(3, 192, 288)]
    public void TheJitter_IsPlusOrMinusTwentyPercent(int deferrals, double minSeconds, double maxSeconds)
    {
        Assert.Equal(minSeconds, Policy.NextDelay(deferrals, new FixedJitter(0)).TotalSeconds, 6);
        Assert.Equal(maxSeconds, Policy.NextDelay(deferrals, new FixedJitter(1)).TotalSeconds, 6);
    }

    [Fact]
    public void AtTheCap_TheJitteredDelayStaysWithinTheHardCap() =>
        Assert.InRange(Policy.NextDelay(10, new FixedJitter(0)).TotalMinutes, 24, 30);

    [Fact]
    public void AJitterSourceOutsideItsRange_IsClamped()
    {
        Assert.Equal(Policy.NextDelay(0, new FixedJitter(1)), Policy.NextDelay(0, new FixedJitter(7)));
        Assert.Equal(Policy.NextDelay(0, new FixedJitter(0)), Policy.NextDelay(0, new FixedJitter(-3)));
    }

    [Fact]
    public void ANegativeDeferralCount_IsRefused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Policy.NextDelay(-1, new FixedJitter()));

    [Theory]
    [InlineData(0, true)]
    [InlineData(7, true)]
    [InlineData(8, false)]
    [InlineData(9, false)]
    public void AtMostEightSendAttempts(int sends, bool left) => Assert.Equal(left, Policy.HasSendAttemptsLeft(sends));
}

public sealed class MaxAgeTests
{
    private static readonly DateTimeOffset T0 = TestData.T0;

    [Fact]
    public void AnOrderOrMerchantNotification_LivesTwentyFourHours() =>
        Assert.All(
            NotificationKind.All.Where(kind => !kind.IsSecurityEmail),
            kind => Assert.Equal(T0.AddHours(24), MaxAge.ExpiresAt(kind, T0, null)));

    [Fact]
    public void TheTokenExpiry_IsIgnoredByAnOrderNotification() =>
        Assert.Equal(T0.AddHours(24), MaxAge.ExpiresAt(NotificationKind.OrderConfirmed, T0, T0.AddMinutes(5)));

    [Fact]
    public void AConfirmationWithoutExpiry_LivesTwentyFourHours() =>
        Assert.Equal(T0.AddHours(24), MaxAge.ExpiresAt(NotificationKind.AccountConfirmation, T0, null));

    [Fact]
    public void AResetWithoutExpiry_LivesOneHour() =>
        Assert.Equal(T0.AddHours(1), MaxAge.ExpiresAt(NotificationKind.SecurityReset, T0, null));

    [Fact]
    public void ASecurityEmail_LivesUntilTheEarlierOfTheTokenExpiryAndTheCap()
    {
        Assert.Equal(T0.AddMinutes(20), MaxAge.ExpiresAt(NotificationKind.SecurityReset, T0, T0.AddMinutes(20)));
        Assert.Equal(T0.AddHours(1), MaxAge.ExpiresAt(NotificationKind.SecurityReset, T0, T0.AddHours(5)));
        Assert.Equal(T0.AddHours(3), MaxAge.ExpiresAt(NotificationKind.AccountConfirmation, T0, T0.AddHours(3)));
        Assert.Equal(T0.AddHours(24), MaxAge.ExpiresAt(NotificationKind.AccountConfirmation, T0, T0.AddDays(7)));
    }
}

public sealed class StaleFactRuleTests
{
    [Fact]
    public void TheDefaultLimit_IsSeventyTwoHours() => Assert.Equal(TimeSpan.FromHours(72), StaleFactRule.DefaultMaxFactAge);

    [Theory]
    [InlineData(71, false)]
    [InlineData(72, false)]
    [InlineData(73, true)]
    [InlineData(24 * 30, true)]
    public void AFact_IsStaleOnlyWhenStrictlyOlderThanTheLimit(int ageHours, bool stale) =>
        Assert.Equal(stale, StaleFactRule.IsStale(TestData.T0.AddHours(-ageHours), TestData.T0, StaleFactRule.DefaultMaxFactAge));

    [Fact]
    public void AFactFromTheFuture_IsNotStale() =>
        Assert.False(StaleFactRule.IsStale(TestData.T0.AddHours(1), TestData.T0, TimeSpan.FromHours(1)));
}

public sealed class IdempotencyKeyTests
{
    private static readonly Guid OrderId = TestData.OrderId;

    [Theory]
    [MemberData(nameof(CustomerKinds))]
    public void ACustomerKey_IsTheTemplateAndTheOrder(NotificationKind kind) =>
        Assert.Equal($"{kind.Key}:{OrderId:D}", IdempotencyKeys.Customer(kind, OrderId));

    public static TheoryData<NotificationKind> CustomerKinds() =>
        new(NotificationKind.All.Where(kind => !kind.IsSecurityEmail && kind != NotificationKind.MerchantOrderReceived));

    [Fact]
    public void TheMerchantKeys_AreTheParentAndOneChildPerSubject()
    {
        Assert.Equal($"merchant-order-received:{OrderId:D}", IdempotencyKeys.MerchantParent(OrderId));
        Assert.Equal($"merchant-order-received:{OrderId:D}:subject-1", IdempotencyKeys.MerchantChild(OrderId, "subject-1"));
        Assert.NotEqual(IdempotencyKeys.MerchantChild(OrderId, "subject-1"), IdempotencyKeys.MerchantChild(OrderId, "subject-2"));
    }

    [Fact]
    public void ASecurityKey_IsTheClientAndTheDelivery()
    {
        var deliveryId = Guid.Parse("0193d1a0-0000-7000-8000-000000000001");
        Assert.Equal($"security:svc-identity:{deliveryId:D}", IdempotencyKeys.Security("svc-identity", deliveryId));
    }

    [Theory]
    [InlineData(typeof(ArgumentException), "customer-merchant")]
    [InlineData(typeof(ArgumentException), "customer-security")]
    public void ACustomerKey_IsRefusedForTheOtherKinds(Type expected, string which)
    {
        var kind = which == "customer-merchant" ? NotificationKind.MerchantOrderReceived : NotificationKind.AccountConfirmation;
        Assert.Throws(expected, () => IdempotencyKeys.Customer(kind, OrderId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a:b")]
    [InlineData("tab\there")]
    public void ASubjectOrClientThatCouldForgeAnotherKey_IsRefused(string token)
    {
        Assert.Throws<ArgumentException>(() => IdempotencyKeys.MerchantChild(OrderId, token));
        Assert.Throws<ArgumentException>(() => IdempotencyKeys.Security(token, OrderId));
    }

    [Fact]
    public void AnEmptyID_IsRefused() => Assert.Throws<ArgumentException>(() => IdempotencyKeys.MerchantParent(Guid.Empty));

    [Fact]
    public void AKeyOverTheColumnBound_IsRefused() =>
        Assert.Throws<ArgumentException>(() => IdempotencyKeys.MerchantChild(OrderId, new string('s', 200)));
}

public sealed class PreferencePolicyTests
{
    [Theory]
    [InlineData(NotificationCategory.Security, true)]
    [InlineData(NotificationCategory.OrderUpdates, true)]
    [InlineData(NotificationCategory.MerchantOrderActivity, false)]
    public void OnlyTheMerchantCategory_IsOptional(NotificationCategory category, bool mandatory) =>
        Assert.Equal(mandatory, PreferencePolicy.IsMandatory(category));

    [Theory]
    [InlineData(NotificationCategory.Security, false, true)]
    [InlineData(NotificationCategory.OrderUpdates, false, true)]
    [InlineData(NotificationCategory.MerchantOrderActivity, false, false)]
    [InlineData(NotificationCategory.MerchantOrderActivity, true, true)]
    public void AMandatoryCategory_IsAlwaysOn_AnOptionalOneFollowsTheStoredValue(NotificationCategory category, bool stored, bool enabled) =>
        Assert.Equal(enabled, PreferencePolicy.IsEnabled(category, stored));

    [Fact]
    public void AnOptionalCategory_IsOnByDefault() => Assert.True(PreferencePolicy.IsEnabled(NotificationCategory.MerchantOrderActivity, null));

    [Fact]
    public void TheCategoriesAreListedInTheApisOrder() =>
        Assert.Equal(
            ["Security", "OrderUpdates", "MerchantOrderActivity"],
            NotificationCategories.All.Select(category => category.ToString()));

    [Theory]
    [InlineData("Security", true)]
    [InlineData("MerchantOrderActivity", true)]
    [InlineData("security", false)]
    [InlineData("Marketing", false)]
    [InlineData(null, false)]
    public void ACategoryNameIsParsedExactly(string? name, bool known) => Assert.Equal(known, NotificationCategories.TryParse(name, out _));
}

public sealed class NotificationPreferenceTests
{
    [Fact]
    public void AFirstChoiceAwayFromTheDefault_CreatesTheRowAndAnAuditRecord()
    {
        var preference = NotificationPreference.Create("sub-1", NotificationCategory.MerchantOrderActivity, false, TestData.T0, "corr", out var change);

        Assert.NotNull(preference);
        Assert.False(preference.Enabled);
        Assert.Equal(new PreferenceChange("sub-1", NotificationCategory.MerchantOrderActivity, true, false, TestData.T0, "corr"), change);
    }

    [Fact]
    public void AFirstChoiceEqualToTheDefault_WritesNothing()
    {
        Assert.Null(NotificationPreference.Create("sub-1", NotificationCategory.MerchantOrderActivity, true, TestData.T0, null, out var change));
        Assert.Null(change);
    }

    [Fact]
    public void AChange_IsAudited_AndARepeatIsANoOp()
    {
        var preference = NotificationPreference.Restore("sub-1", NotificationCategory.MerchantOrderActivity, false, TestData.T0);

        var change = preference.SetEnabled(true, TestData.T0.AddHours(1), "corr-2");
        Assert.Equal(new PreferenceChange("sub-1", NotificationCategory.MerchantOrderActivity, false, true, TestData.T0.AddHours(1), "corr-2"), change);
        Assert.True(preference.Enabled);
        Assert.Equal(TestData.T0.AddHours(1), preference.UpdatedAt);

        Assert.Null(preference.SetEnabled(true, TestData.T0.AddHours(2), "corr-3"));
        Assert.Equal(TestData.T0.AddHours(1), preference.UpdatedAt);
    }

    [Theory]
    [InlineData(NotificationCategory.Security)]
    [InlineData(NotificationCategory.OrderUpdates)]
    public void AMandatoryCategory_HasNoPreference(NotificationCategory category) =>
        Assert.Throws<InvalidOperationException>(() => NotificationPreference.Create("sub-1", category, false, TestData.T0, null, out _));
}

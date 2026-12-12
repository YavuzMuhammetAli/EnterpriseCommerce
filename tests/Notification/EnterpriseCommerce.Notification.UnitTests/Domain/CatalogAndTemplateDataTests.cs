using EnterpriseCommerce.Notification.Domain.Notifications;
using EnterpriseCommerce.Notification.Domain.Preferences;

namespace EnterpriseCommerce.Notification.UnitTests.Domain;

public sealed class NotificationKindCatalogTests
{
    [Fact]
    public void TheCatalog_HoldsTheNineTemplatesOfTheDesign() =>
        Assert.Equal(
            [
                "account-confirmation", "password-reset", "order-confirmed", "merchant-order-received", "order-expired",
                "payment-declined", "shipment-dispatched", "order-delivered", "fulfillment-cancelled",
            ],
            NotificationKind.All.Select(kind => kind.Key));

    [Theory]
    [InlineData("account-confirmation", NotificationCategory.Security, RecipientRole.AccountHolder)]
    [InlineData("password-reset", NotificationCategory.Security, RecipientRole.AccountHolder)]
    [InlineData("order-confirmed", NotificationCategory.OrderUpdates, RecipientRole.Customer)]
    [InlineData("merchant-order-received", NotificationCategory.MerchantOrderActivity, RecipientRole.MerchantMember)]
    [InlineData("order-expired", NotificationCategory.OrderUpdates, RecipientRole.Customer)]
    [InlineData("payment-declined", NotificationCategory.OrderUpdates, RecipientRole.Customer)]
    [InlineData("shipment-dispatched", NotificationCategory.OrderUpdates, RecipientRole.Customer)]
    [InlineData("order-delivered", NotificationCategory.OrderUpdates, RecipientRole.Customer)]
    [InlineData("fulfillment-cancelled", NotificationCategory.OrderUpdates, RecipientRole.Customer)]
    public void EachKind_HasItsCategoryAndRecipientRole(string key, NotificationCategory category, RecipientRole role)
    {
        Assert.True(NotificationKind.TryParse(key, out var kind));
        Assert.Equal(category, kind.Category);
        Assert.Equal(role, kind.RecipientRole);
        Assert.Equal(1, kind.TemplateVersion);
        Assert.Equal(key, kind.ToString());
    }

    [Fact]
    public void OnlyTheTwoSecurityKinds_AreSecurityEmails_AndTheRestAreOrderBased()
    {
        Assert.Equal(["account-confirmation", "password-reset"], NotificationKind.All.Where(kind => kind.IsSecurityEmail).Select(kind => kind.Key));
        Assert.All(NotificationKind.All.Where(kind => !kind.IsSecurityEmail), kind => Assert.True(kind.IsOrderBased));
        Assert.All(NotificationKind.All.Where(kind => kind.IsSecurityEmail), kind => Assert.Empty(kind.Keys));
    }

    [Fact]
    public void TheMandatoryKinds_AreEverythingExceptTheMerchantEmail() =>
        Assert.Equal(
            ["merchant-order-received"],
            NotificationKind.All.Where(kind => !PreferencePolicy.IsMandatory(kind.Category)).Select(kind => kind.Key));

    [Theory]
    [InlineData("EmailConfirmation", "account-confirmation")]
    [InlineData("PasswordReset", "password-reset")]
    public void APurpose_MapsToItsKind_AndBack(string wire, string key)
    {
        Assert.True(NotificationEnumExtensions.TryParsePurpose(wire, out var purpose));
        Assert.Equal(key, NotificationKind.ForPurpose(purpose).Key);
        Assert.Equal(wire, purpose.ToWireName());
    }

    [Theory]
    [InlineData("emailconfirmation")]
    [InlineData("Reset")]
    [InlineData("")]
    [InlineData(null)]
    public void AnUnknownPurpose_IsNotParsed(string? value) => Assert.False(NotificationEnumExtensions.TryParsePurpose(value, out _));

    [Fact]
    public void AnUnknownKey_IsNotParsed() => Assert.False(NotificationKind.TryParse("order-shipped", out _));

    [Theory]
    [InlineData("account-confirmation", 24)]
    [InlineData("password-reset", 1)]
    public void TheSecurityKinds_CarryTheirPurposeCap(string key, int hours)
    {
        NotificationKind.TryParse(key, out var kind);
        Assert.Equal(TimeSpan.FromHours(hours), kind.SecurityMaxAge);
    }
}

public sealed class TemplateDataTests
{
    private static Dictionary<string, string?> Valid(NotificationKind kind) =>
        TestData.Data(kind).Values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value);

    [Theory]
    [MemberData(nameof(OrderKinds))]
    public void ValidData_IsAccepted_ForEveryOrderKind(NotificationKind kind)
    {
        Assert.True(TemplateData.TryCreate(kind, Valid(kind), out var data, out var error));
        Assert.Null(error);
        Assert.Equal(TestData.OrderNumber, data.OrderNumber);
        Assert.Null(data.ValidateFor(kind));
    }

    public static TheoryData<NotificationKind> OrderKinds() => new(NotificationKind.All.Where(kind => kind.IsOrderBased));

    [Fact]
    public void ASecurityKind_HasNoTemplateData()
    {
        Assert.True(TemplateData.TryCreate(NotificationKind.AccountConfirmation, new Dictionary<string, string?>(), out var data, out _));
        Assert.Same(TemplateData.Empty, data);
        Assert.False(TemplateData.TryCreate(NotificationKind.AccountConfirmation, new Dictionary<string, string?> { ["orderNumber"] = TestData.OrderNumber }, out _, out var error));
        Assert.Equal("template-data-key-not-allowed", error);
    }

    [Fact]
    public void AKeyTheKindDoesNotAllow_IsRefused_SoNoPersonalDataCanSlipIn()
    {
        var values = Valid(NotificationKind.OrderConfirmed);
        values["email"] = "user@example.test";

        Assert.False(TemplateData.TryCreate(NotificationKind.OrderConfirmed, values, out _, out var error));
        Assert.Equal("template-data-key-not-allowed", error);
    }

    [Fact]
    public void AnAllowedKeyOfAnotherKind_IsRefused()
    {
        var values = Valid(NotificationKind.OrderExpired);
        values[TemplateKeys.CarrierName] = "Parcel Express";

        Assert.False(TemplateData.TryCreate(NotificationKind.OrderExpired, values, out _, out var error));
        Assert.Equal("template-data-key-not-allowed", error);
    }

    [Fact]
    public void ARequiredKeyThatIsMissingOrNull_IsRefused()
    {
        var missing = Valid(NotificationKind.OrderConfirmed);
        missing.Remove(TemplateKeys.Total);
        Assert.False(TemplateData.TryCreate(NotificationKind.OrderConfirmed, missing, out _, out var error));
        Assert.Equal("template-data-key-missing", error);

        var nulled = Valid(NotificationKind.OrderConfirmed);
        nulled[TemplateKeys.Total] = null;
        Assert.False(TemplateData.TryCreate(NotificationKind.OrderConfirmed, nulled, out _, out error));
        Assert.Equal("template-data-value-invalid", error);
    }

    [Fact]
    public void TheTrackingReference_IsOptional_AndANullOneIsDropped()
    {
        var values = Valid(NotificationKind.ShipmentDispatched);
        values[TemplateKeys.TrackingReference] = null;

        Assert.True(TemplateData.TryCreate(NotificationKind.ShipmentDispatched, values, out var data, out _));
        Assert.False(data.Values.ContainsKey(TemplateKeys.TrackingReference));

        values.Remove(TemplateKeys.TrackingReference);
        Assert.True(TemplateData.TryCreate(NotificationKind.ShipmentDispatched, values, out _, out _));
    }

    [Theory]
    [InlineData("orderNumber", "EC-123")]
    [InlineData("orderNumber", "EC-00000000AB")]
    [InlineData("orderNumber", "XX-0000000042")]
    [InlineData("orderNumber", "")]
    [InlineData("total", "59.999")]
    [InlineData("total", "-5.00")]
    [InlineData("total", "59,90")]
    [InlineData("total", "5.")]
    [InlineData("total", "1234567890123.00")]
    [InlineData("currency", "eur")]
    [InlineData("currency", "EURO")]
    [InlineData("currency", "E1R")]
    public void AValueOutsideItsFormat_IsRefused(string key, string value)
    {
        var values = Valid(NotificationKind.OrderConfirmed);
        values[key] = value;

        Assert.False(TemplateData.TryCreate(NotificationKind.OrderConfirmed, values, out _, out var error));
        Assert.Equal("template-data-value-invalid", error);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("59.9")]
    [InlineData("59.90")]
    [InlineData("123456789012.99")]
    public void AnAmount_AllowsUpToTwoDecimals(string amount)
    {
        var values = Valid(NotificationKind.OrderConfirmed);
        values[TemplateKeys.Total] = amount;
        Assert.True(TemplateData.TryCreate(NotificationKind.OrderConfirmed, values, out _, out _));
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("  padded ")]
    [InlineData("tab\tname")]
    [InlineData("")]
    public void TheCarrierName_IsTheOnlyFreeText_ButItIsBounded(string carrier)
    {
        var values = Valid(NotificationKind.ShipmentDispatched);
        values[TemplateKeys.CarrierName] = carrier;
        Assert.False(TemplateData.TryCreate(NotificationKind.ShipmentDispatched, values, out _, out _));
    }

    [Fact]
    public void ALongCarrierName_IsRefused_AtOneHundredCharacters()
    {
        var values = Valid(NotificationKind.ShipmentDispatched);
        values[TemplateKeys.CarrierName] = new string('c', 100);
        Assert.True(TemplateData.TryCreate(NotificationKind.ShipmentDispatched, values, out _, out _));
        values[TemplateKeys.CarrierName] = new string('c', 101);
        Assert.False(TemplateData.TryCreate(NotificationKind.ShipmentDispatched, values, out _, out _));
    }

    [Theory]
    [InlineData("TRACK 123")]
    [InlineData("TRACK_123")]
    [InlineData("é")]
    public void ATrackingReference_AllowsLettersDigitsAndHyphensOnly(string tracking)
    {
        var values = Valid(NotificationKind.ShipmentDispatched);
        values[TemplateKeys.TrackingReference] = tracking;
        Assert.False(TemplateData.TryCreate(NotificationKind.ShipmentDispatched, values, out _, out _));

        values[TemplateKeys.TrackingReference] = new string('T', 65);
        Assert.False(TemplateData.TryCreate(NotificationKind.ShipmentDispatched, values, out _, out _));
    }

    [Fact]
    public void MoreKeysThanTheBound_AreRefused()
    {
        var values = Valid(NotificationKind.OrderConfirmed);
        for (var i = 0; i < TemplateData.MaxKeys; i++)
        {
            values[$"k{i}"] = "v";
        }

        Assert.False(TemplateData.TryCreate(NotificationKind.OrderConfirmed, values, out _, out var error));
        Assert.Equal("template-data-too-many-keys", error);
    }

    [Fact]
    public void AnEmptyOrOverlongKeyName_IsRefused()
    {
        var empty = Valid(NotificationKind.OrderExpired);
        empty[string.Empty] = "v";
        Assert.Equal("template-data-key-invalid", TemplateData.Validate(NotificationKind.OrderExpired, empty));

        var tooLong = Valid(NotificationKind.OrderExpired);
        tooLong[new string('k', TemplateData.MaxKeyLength + 1)] = "v";
        Assert.Equal("template-data-key-invalid", TemplateData.Validate(NotificationKind.OrderExpired, tooLong));
    }

    [Fact]
    public void TheDataOfOneKind_IsNotValidForAnother() =>
        Assert.NotNull(TestData.Data(NotificationKind.OrderConfirmed).ValidateFor(NotificationKind.OrderExpired));

    [Fact]
    public void TheValues_AreACopy_ACallerCannotChangeAfterwards()
    {
        var values = Valid(NotificationKind.OrderExpired);
        TemplateData.TryCreate(NotificationKind.OrderExpired, values, out var data, out _);
        values[TemplateKeys.OrderNumber] = "EC-9999999999";

        Assert.Equal(TestData.OrderNumber, data.OrderNumber);
    }
}

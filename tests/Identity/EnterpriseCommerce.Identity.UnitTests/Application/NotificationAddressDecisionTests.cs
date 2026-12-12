using EnterpriseCommerce.Identity.Application.Accounts;
using EnterpriseCommerce.Identity.Domain.Accounts;

namespace EnterpriseCommerce.Identity.UnitTests.Application;

/// <summary>The decision order of the notification address (ADR-043 section 2): the address only for an active, confirmed account.</summary>
public sealed class NotificationAddressDecisionTests
{
    private const string Address = "alice@example.test";

    [Fact]
    public void UnknownAccount_IsNotFound() =>
        Assert.Equal(NotificationAddressResult.NotFound, ResolveNotificationAddressHandler.Evaluate(null).Result);

    [Fact]
    public void DisabledAccount_IsInactive_WithNoAddress_EvenWhenConfirmed()
    {
        var answer = ResolveNotificationAddressHandler.Evaluate(new AccountEmailState(AccountStatus.Disabled, true, "ALICE@EXAMPLE.TEST", Address));

        Assert.Equal((NotificationAddressResult.Inactive, (string?)null), (answer.Result, answer.Email));
    }

    [Fact]
    public void UnconfirmedAccount_IsUnverified_WithNoAddress()
    {
        var answer = ResolveNotificationAddressHandler.Evaluate(new AccountEmailState(AccountStatus.Active, false, "ALICE@EXAMPLE.TEST", Address));

        Assert.Equal((NotificationAddressResult.Unverified, (string?)null), (answer.Result, answer.Email));
    }

    [Fact]
    public void ActiveConfirmedAccount_IsDeliverable_WithTheStoredAddress()
    {
        var answer = ResolveNotificationAddressHandler.Evaluate(new AccountEmailState(AccountStatus.Active, true, "ALICE@EXAMPLE.TEST", Address));

        Assert.Equal((NotificationAddressResult.Deliverable, Address), (answer.Result, answer.Email));
    }

    [Fact]
    public void AnActiveConfirmedAccountWithoutAnAddress_IsNeverDeliverable() =>
        Assert.Equal(NotificationAddressResult.Unverified, ResolveNotificationAddressHandler.Evaluate(new AccountEmailState(AccountStatus.Active, true, null, null)).Result);

    [Fact]
    public void TheStateAndTheAnswer_NeverPrintTheAddress()
    {
        var state = new AccountEmailState(AccountStatus.Active, true, "ALICE@EXAMPLE.TEST", Address);

        Assert.DoesNotContain("example.test", state.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.test", ResolveNotificationAddressHandler.Evaluate(state).ToString(), StringComparison.OrdinalIgnoreCase);
    }
}

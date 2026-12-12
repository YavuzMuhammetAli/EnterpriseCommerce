using EnterpriseCommerce.Notification.Application.Delivery;
using EnterpriseCommerce.Notification.Application.Intake;
using EnterpriseCommerce.Notification.Domain.Notifications;

namespace EnterpriseCommerce.Notification.UnitTests.Application;

public sealed class AcceptSecurityEmailTests
{
    private static readonly Guid DeliveryId = Guid.Parse("0193d1a0-0000-7000-8000-000000000001");

    private const string ConfirmLink = "https://accounts.example.test/account/confirm-email?token=abc123";

    private readonly FakeSecurityStore _store = new();
    private readonly FakeClock _clock = new();
    private readonly FakeProtector _protector = new();

    private AcceptSecurityEmail Intake(SecurityEmailIntakeSettings? settings = null) =>
        new(_store, _protector, _clock, settings ?? new SecurityEmailIntakeSettings { AllowedLinkOrigins = ["https://accounts.example.test"] });

    private static SecurityEmailRequest Request(
        string? key = null,
        Guid? deliveryId = null,
        string? purpose = "EmailConfirmation",
        string? recipient = "User@Example.test",
        string? link = ConfirmLink,
        DateTimeOffset? expiresAt = null,
        string clientId = "svc-identity") =>
        new(clientId, key ?? DeliveryId.ToString(), deliveryId ?? DeliveryId, purpose, recipient, link, expiresAt, "corr-9");

    private Task<SecurityEmailResult> AcceptAsync(SecurityEmailRequest request, SecurityEmailIntakeSettings? settings = null) =>
        Intake(settings).AcceptAsync(request, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AValidRequest_IsAccepted_AsANewPendingNotification_WithItsEncryptedContent()
    {
        var result = await AcceptAsync(Request());

        Assert.Equal(SecurityEmailResultKind.New, result.Kind);
        Assert.Equal(NotificationStatus.Pending, result.Status);
        var (notification, content, fingerprint) = Assert.Single(_store.Rows).Value;
        Assert.Equal(notification.Id, result.NotificationId);
        Assert.Equal($"security:svc-identity:{DeliveryId:D}", notification.IdempotencyKey);
        Assert.Equal("account-confirmation", notification.Kind.Key);
        Assert.Equal(NotificationCategory.Security, notification.Category);
        Assert.Equal(TestData.T0.AddHours(24), notification.ExpiresAt);
        Assert.Equal("corr-9", notification.CorrelationId);
        Assert.Null(notification.RecipientSubject);
        Assert.Equal(64, fingerprint.Length);
        Assert.Equal(_protector.Protect(new SecurityEmailContent("user@example.test", ConfirmLink)), content);
    }

    [Fact]
    public async Task APasswordReset_GetsItsOwnKindAndAOneHourMaxAge()
    {
        var link = "https://accounts.example.test/account/reset-password?token=zzz";

        var result = await AcceptAsync(Request(purpose: "PasswordReset", link: link));

        Assert.Equal(SecurityEmailResultKind.New, result.Kind);
        var notification = Assert.Single(_store.Rows).Value.Notification;
        Assert.Equal("password-reset", notification.Kind.Key);
        Assert.Equal(TestData.T0.AddHours(1), notification.ExpiresAt);
    }

    [Fact]
    public async Task TheTokenExpiry_BoundsTheMaxAge()
    {
        await AcceptAsync(Request(expiresAt: TestData.T0.AddMinutes(30)));

        Assert.Equal(TestData.T0.AddMinutes(30), Assert.Single(_store.Rows).Value.Notification.ExpiresAt);
    }

    [Fact]
    public async Task ARepeatWithTheSameContent_IsAReplay_WithTheCurrentStatus_AndWritesNothingNew()
    {
        var first = await AcceptAsync(Request());
        _store.Rows.Values.Single().Notification.Claim("w", TestData.T0.AddMinutes(1), TestData.T0, RetryPolicy.Default, TestData.NoJitter);

        var again = await AcceptAsync(Request(recipient: " USER@example.test "));

        Assert.Equal(SecurityEmailResultKind.Replay, again.Kind);
        Assert.Equal(first.NotificationId, again.NotificationId);
        Assert.Equal(NotificationStatus.Processing, again.Status);
        Assert.Equal(1, _store.Adds);
    }

    [Theory]
    [InlineData("purpose")]
    [InlineData("recipient")]
    [InlineData("link")]
    [InlineData("expiresAt")]
    public async Task ARepeatWithDifferentContent_IsKeyReuse_NeverAReplay(string changed)
    {
        await AcceptAsync(Request(expiresAt: TestData.T0.AddHours(2)));
        var link = "https://accounts.example.test/account/reset-password?token=abc123";

        var different = changed switch
        {
            "purpose" => Request(purpose: "PasswordReset", link: link, expiresAt: TestData.T0.AddHours(2)),
            "recipient" => Request(recipient: "other@example.test", expiresAt: TestData.T0.AddHours(2)),
            "link" => Request(link: ConfirmLink + "x", expiresAt: TestData.T0.AddHours(2)),
            _ => Request(expiresAt: TestData.T0.AddHours(3)),
        };

        var result = await AcceptAsync(different);

        Assert.Equal(SecurityEmailResultKind.KeyReuse, result.Kind);
        Assert.Null(result.NotificationId);
        Assert.Equal(1, _store.Adds);
    }

    [Fact]
    public async Task ARepeatAfterATerminalState_StillReplies_WithTheTerminalStatus()
    {
        await AcceptAsync(Request());
        var row = _store.Rows.Values.Single().Notification;
        row.Claim("w", TestData.T0.AddMinutes(1), TestData.T0, RetryPolicy.Default, TestData.NoJitter);
        row.Suppress("w", "recipient-ineligible", TestData.T0);

        var again = await AcceptAsync(Request());

        Assert.Equal(SecurityEmailResultKind.Replay, again.Kind);
        Assert.Equal(NotificationStatus.Suppressed, again.Status);
    }

    [Fact]
    public async Task ARequestThatLosesTheInsertRace_IsJudgedAgainstTheWinner()
    {
        var fingerprint = AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.EmailConfirmation, "user@example.test", ConfirmLink, null);
        _store.RaceWinner = new ExistingSecurityEmail(Guid.NewGuid(), NotificationStatus.Pending, fingerprint);

        Assert.Equal(SecurityEmailResultKind.Replay, (await AcceptAsync(Request())).Kind);

        _store.RaceWinner = new ExistingSecurityEmail(Guid.NewGuid(), NotificationStatus.Pending, "different");
        Assert.Equal(SecurityEmailResultKind.KeyReuse, (await AcceptAsync(Request())).Kind);
    }

    [Fact]
    public async Task TheSameDeliveryFromAnotherClient_IsAnotherNotification()
    {
        await AcceptAsync(Request());
        var other = await AcceptAsync(Request(clientId: "svc-other"));

        Assert.Equal(SecurityEmailResultKind.New, other.Kind);
        Assert.Equal(2, _store.Rows.Count);
    }

    public static TheoryData<string, SecurityEmailRequest, string> InvalidRequests() => new()
    {
        { "no key", Request() with { IdempotencyKey = null }, "Idempotency-Key" },
        { "key not a guid", Request() with { IdempotencyKey = "abc" }, "Idempotency-Key" },
        { "key differs from deliveryId", Request(key: Guid.NewGuid().ToString()), "Idempotency-Key" },
        { "no deliveryId", Request() with { DeliveryId = null }, "deliveryId" },
        { "empty deliveryId", Request(deliveryId: Guid.Empty, key: Guid.Empty.ToString()), "deliveryId" },
        { "no purpose", Request(purpose: null), "purpose" },
        { "unknown purpose", Request(purpose: "Newsletter"), "purpose" },
        { "purpose in another case", Request(purpose: "emailconfirmation"), "purpose" },
        { "no recipient", Request(recipient: null), "recipient" },
        { "blank recipient", Request(recipient: "  "), "recipient" },
        { "recipient without a domain", Request(recipient: "user"), "recipient" },
        { "recipient with a display name", Request(recipient: "User <user@example.test>"), "recipient" },
        { "recipient with two addresses", Request(recipient: "a@example.test,b@example.test"), "recipient" },
        { "recipient with a space inside", Request(recipient: "us er@example.test"), "recipient" },
        { "recipient with a newline", Request(recipient: "user@example.test\r\nBcc: x@example.test"), "recipient" },
        { "recipient over 254 characters", Request(recipient: new string('a', 250) + "@example.test"), "recipient" },
        { "no link", Request(link: null), "link" },
        { "link not absolute", Request(link: "/account/confirm-email?token=abc"), "link" },
        { "link over http", Request(link: "http://accounts.example.test/account/confirm-email?token=abc"), "link" },
        { "link of another origin", Request(link: "https://evil.example.test/account/confirm-email?token=abc"), "link" },
        { "link of a look-alike origin", Request(link: "https://accounts.example.test.evil.test/account/confirm-email?token=abc"), "link" },
        { "link of another port", Request(link: "https://accounts.example.test:8443/account/confirm-email?token=abc"), "link" },
        { "link with user info", Request(link: "https://user:pw@accounts.example.test/account/confirm-email?token=abc"), "link" },
        { "link with another path", Request(link: "https://accounts.example.test/account/login?token=abc"), "link" },
        { "link with the other purpose's path", Request(link: "https://accounts.example.test/account/reset-password?token=abc"), "link" },
        { "link with a fragment", Request(link: ConfirmLink + "#x"), "link" },
        { "link with a control character", Request(link: ConfirmLink + "\n"), "link" },
        { "link over 2048 characters", Request(link: ConfirmLink + new string('a', 2100)), "link" },
        { "expiry in the past", Request(expiresAt: TestData.T0.AddSeconds(-1)), "expiresAtUtc" },
        { "expiry now", Request(expiresAt: TestData.T0), "expiresAtUtc" },
        { "client with a colon", Request(clientId: "svc:identity"), "clientId" },
    };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task AnInvalidRequest_IsRefused_NamingTheMember_AndNothingIsStored(string reason, SecurityEmailRequest request, string member)
    {
        Assert.NotEmpty(reason);

        var result = await AcceptAsync(request);

        Assert.Equal(SecurityEmailResultKind.Invalid, result.Kind);
        Assert.Contains(member, result.Errors!.Keys);
        Assert.Empty(_store.Rows);
        Assert.Equal(0, _store.Adds);
    }

    [Fact]
    public async Task TheErrors_NeverEchoTheValuesOfTheRequest()
    {
        var result = await AcceptAsync(Request(recipient: "secret-person", link: "http://evil.example.test/steal?token=SECRET-TOKEN", purpose: "Newsletter"));

        var text = string.Join(' ', result.Errors!.SelectMany(pair => pair.Value.Prepend(pair.Key)));
        Assert.DoesNotContain("secret-person", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-TOKEN", text, StringComparison.Ordinal);
        Assert.DoesNotContain("evil.example.test", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Newsletter", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithNoAllowedOrigins_EveryLinkIsRefused_EvenInDevelopment()
    {
        var result = await AcceptAsync(Request(link: "https://localhost/account/confirm-email?token=abc"), new SecurityEmailIntakeSettings());

        Assert.Equal(SecurityEmailResultKind.Invalid, result.Kind);
        Assert.Contains("link", result.Errors!.Keys);
    }

    [Fact]
    public async Task TheLandingPathsAndOrigins_AreSettings_AndOriginsMatchCaseInsensitively()
    {
        var settings = new SecurityEmailIntakeSettings
        {
            AllowedLinkOrigins = ["https://ACCOUNTS.example.test", "https://other.example.test:8443"],
            ConfirmationPath = "/id/confirm",
        };

        Assert.Equal(SecurityEmailResultKind.New, (await AcceptAsync(Request(link: "https://accounts.example.test/id/confirm?token=a"), settings)).Kind);

        var second = Guid.CreateVersion7();
        Assert.Equal(
            SecurityEmailResultKind.New,
            (await AcceptAsync(Request(key: second.ToString(), deliveryId: second, link: "https://other.example.test:8443/id/confirm?token=b"), settings)).Kind);

        var third = Guid.CreateVersion7();
        Assert.Equal(
            SecurityEmailResultKind.Invalid,
            (await AcceptAsync(Request(key: third.ToString(), deliveryId: third, link: ConfirmLink), settings)).Kind);
    }

    [Fact]
    public void TheFingerprint_IsStable_AndCoversEveryMember()
    {
        var baseline = AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.EmailConfirmation, "user@example.test", ConfirmLink, null);

        Assert.Equal(baseline, AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.EmailConfirmation, "user@example.test", ConfirmLink, null));
        Assert.Matches("^[0-9a-f]{64}$", baseline);
        Assert.NotEqual(baseline, AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.Reset, "user@example.test", ConfirmLink, null));
        Assert.NotEqual(baseline, AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.EmailConfirmation, "user2@example.test", ConfirmLink, null));
        Assert.NotEqual(baseline, AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.EmailConfirmation, "user@example.test", ConfirmLink + "1", null));
        Assert.NotEqual(baseline, AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.EmailConfirmation, "user@example.test", ConfirmLink, TestData.T0));
    }

    [Fact]
    public void TheFingerprint_TreatsTheSameInstantInAnyOffsetAsEqual() =>
        Assert.Equal(
            AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.EmailConfirmation, "u@example.test", ConfirmLink, TestData.T0),
            AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.EmailConfirmation, "u@example.test", ConfirmLink, TestData.T0.ToOffset(TimeSpan.FromHours(3))));

    [Fact]
    public void TheFingerprint_DoesNotContainTheAddressOrTheLink()
    {
        var fingerprint = AcceptSecurityEmail.Fingerprint(SecurityEmailPurpose.EmailConfirmation, "user@example.test", ConfirmLink, null);

        Assert.DoesNotContain("user", fingerprint, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", fingerprint, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRequest_NeverPrintsItsAddressOrLink() =>
        Assert.DoesNotContain("example.test", Request().ToString(), StringComparison.Ordinal);
}

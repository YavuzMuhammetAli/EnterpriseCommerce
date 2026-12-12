extern alias IdentityApi;

using System.Net;
using EnterpriseCommerce.Identity.Application.SecurityEmails;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using IdentityProgram = IdentityApi::Program;

namespace EnterpriseCommerce.SecurityEmail.EndToEndTests;

/// <summary>
/// Identity to Notification to the user's inbox, with both services real (ADR-042): the confirmation and the password reset
/// emails arrive through the fake SMTP server and their links work; a duplicate handover is one email; an unreachable or
/// rejecting Notification never leaves Identity's delivery <c>Sent</c>; and no log holds a link, a token or an address.
/// </summary>
public sealed class SecurityEmailScenarioTests(SecurityEmailFixture fixture) : IClassFixture<SecurityEmailFixture>
{
    private static string NewEmail() => $"e2e-{Guid.NewGuid():N}@example.test";

    private async Task<(string Email, Uri Link, string Token)> RegisterAndReceiveAsync()
    {
        var email = NewEmail();
        await fixture.RegisterAsync(email);
        var mail = Assert.Single(await fixture.WaitForMailsAsync(email));
        var (link, token) = SecurityEmailFixture.LinkOf(mail);
        return (email, link, token);
    }

    private void AssertNoSecretInLogs(string token, string? email = null)
    {
        foreach (var logs in new[] { fixture.IdentityLogs, fixture.NotificationLogs })
        {
            var text = logs.AllText().ToList();
            Assert.NotEmpty(text);
            Assert.DoesNotContain(text, t => t.Contains(token, StringComparison.Ordinal));
            Assert.DoesNotContain(text, t => t.Contains("confirm-email?token", StringComparison.Ordinal) || t.Contains("reset-password?token", StringComparison.Ordinal));
            if (email is not null)
            {
                Assert.DoesNotContain(text, t => t.Contains(email, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public async Task Registration_SendsTheConfirmationEmailThroughNotification_AndItsLinkConfirmsTheAccount()
    {
        fixture.RequireAvailable();

        var (email, link, token) = await RegisterAndReceiveAsync();

        var mail = Assert.Single(await fixture.MailsToAsync(email));
        Assert.Equal("notifications@example.test", mail.From.Mailboxes.Single().Address);
        Assert.Equal("https", link.Scheme);
        Assert.Equal("/account/confirm-email", link.AbsolutePath);
        Assert.Equal(new Uri(SecurityEmailFixture.IdentityAddress, "account/confirm-email").AbsoluteUri, link.GetLeftPart(UriPartial.Path));
        Assert.False(await fixture.IsConfirmedAsync(email));

        // Opening the link as an email scanner would changes nothing; the POST confirms; a replay fails.
        using var browser = fixture.CreateBrowser();
        using (var preview = await browser.GetAsync(link.PathAndQuery, TestContext.Current.CancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        }

        Assert.False(await fixture.IsConfirmedAsync(email));
        Assert.Contains("Your email address is confirmed", await fixture.ConfirmAsync(browser, link, token), StringComparison.Ordinal);
        Assert.True(await fixture.IsConfirmedAsync(email));
        Assert.Contains("invalid or has expired", await fixture.ConfirmAsync(browser, link, token), StringComparison.Ordinal);

        // Identity recorded the handover as sent, and Notification holds one notification that became Sent and lost its content.
        var delivery = await fixture.WaitForFinalDeliveryAsync(email);
        Assert.Equal("Sent", delivery["Status"]);
        var deliveryId = (Guid)delivery["Id"]!;
        Assert.Equal(1, await fixture.NotificationCountAsync(deliveryId));
        await fixture.EventuallyAsync(async () => await fixture.NotificationStatusAsync(deliveryId) == "Sent", "the notification is Sent");
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            fixture.NotificationDatabase,
            "SELECT COUNT(*) FROM ProtectedContents p JOIN Notifications n ON n.Id = p.NotificationId WHERE n.IdempotencyKey = @k",
            ("@k", $"security:svc-identity:{deliveryId:D}")));
        Assert.Equal(new[] { 202 }, fixture.NotificationStatuses.TakeLast(1));

        AssertNoSecretInLogs(token, email);
    }

    [Fact]
    public async Task PasswordReset_SendsTheResetEmail_AndItsLinkChangesThePassword()
    {
        fixture.RequireAvailable();
        var (email, confirmLink, confirmToken) = await RegisterAndReceiveAsync();
        using (var confirmBrowser = fixture.CreateBrowser())
        {
            await fixture.ConfirmAsync(confirmBrowser, confirmLink, confirmToken);
        }

        Assert.True(await fixture.PasswordWorksAsync(email, SecurityEmailFixture.Password));

        using var browser = fixture.CreateBrowser();
        using (var forgot = await fixture.SubmitPageFormAsync(browser, "/account/forgot-password", new Dictionary<string, string> { ["Email"] = email }))
        {
            Assert.Equal("/account/reset-requested", forgot.Headers.Location?.OriginalString);
        }

        var mail = (await fixture.WaitForMailsAsync(email, 2))[1];
        var (link, token) = SecurityEmailFixture.LinkOf(mail);
        Assert.Equal("/account/reset-password", link.AbsolutePath);
        Assert.NotEqual(confirmToken, token);

        using var reset = await fixture.SubmitPageFormAsync(browser, "/account/reset-password?token=" + Uri.EscapeDataString(token), new Dictionary<string, string>
        {
            ["Token"] = token,
            ["Input.Password"] = SecurityEmailFixture.NewPassword,
            ["Input.ConfirmPassword"] = SecurityEmailFixture.NewPassword,
        });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

        Assert.True(await fixture.PasswordWorksAsync(email, SecurityEmailFixture.NewPassword));
        Assert.False(await fixture.PasswordWorksAsync(email, SecurityEmailFixture.Password));

        var resetDelivery = (await fixture.DeliveriesAsync(email))[1];
        Assert.Equal(("PasswordReset", "Sent"), ((string?)resetDelivery["Purpose"], (string?)resetDelivery["Status"]));
        AssertNoSecretInLogs(token, email);
        AssertNoSecretInLogs(confirmToken);
    }

    [Fact]
    public async Task ADuplicateHandover_ALostAnswerAndTheRetryWithTheSameDeliveryId_IsOneNotificationAndOneEmail()
    {
        fixture.RequireAvailable();
        var email = NewEmail();
        fixture.LoseNextResponses(1);

        await fixture.RegisterAsync(email);

        var delivery = await fixture.WaitForFinalDeliveryAsync(email);
        Assert.Equal("Sent", delivery["Status"]);
        Assert.Equal(2, delivery["AttemptCount"]);
        var deliveryId = (Guid)delivery["Id"]!;

        // Notification saw the key twice: the first answer was 202, the retry was the replay, 200.
        Assert.Equal(new[] { 202, 200 }, fixture.NotificationStatuses.TakeLast(2));
        Assert.Equal(1, await fixture.NotificationCountAsync(deliveryId));
        await fixture.EventuallyAsync(async () => await fixture.NotificationStatusAsync(deliveryId) == "Sent", "the notification is Sent");

        // One email, however long one waits for a second.
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Single(await fixture.MailsToAsync(email));
    }

    [Fact]
    public async Task WhenNotificationIsUnreachable_TheDeliveryRetriesWithTheSameIdentity_AndRecoveryDeliversIt()
    {
        fixture.RequireAvailable();
        var email = NewEmail();
        fixture.FailNextHandovers(2);

        await fixture.RegisterAsync(email);

        var delivery = await fixture.WaitForFinalDeliveryAsync(email);
        Assert.Equal(("Sent", 3), ((string?)delivery["Status"], (int)delivery["AttemptCount"]!));
        var deliveryId = (Guid)delivery["Id"]!;
        Assert.Equal(1, await fixture.NotificationCountAsync(deliveryId));
        Assert.Single(await fixture.WaitForMailsAsync(email));
    }

    [Fact]
    public async Task WhenNotificationStaysDown_TheDeliveryIsNeverSent_AndANewEmailAfterRecoveryDelivers()
    {
        fixture.RequireAvailable();
        var email = NewEmail();
        fixture.FailNextHandovers(3);

        await fixture.RegisterAsync(email);

        var failed = await fixture.WaitForFinalDeliveryAsync(email);
        Assert.NotEqual("Sent", failed["Status"]);
        Assert.Equal("Failed", failed["Status"]);
        Assert.Equal("retries-exhausted", failed["ErrorCategory"]);
        Assert.Equal(0, await fixture.NotificationCountAsync((Guid)failed["Id"]!));
        Assert.Empty(await fixture.MailsToAsync(email));

        // Notification is back. The user asks for a new email (after the resend throttle): a new token, a new delivery.
        await fixture.ExecuteAsync(
            fixture.IdentityDatabase,
            "UPDATE SecurityEmailDeliveries SET CreatedAt = DATEADD(minute, -2, CreatedAt) WHERE UserId = @u",
            ("@u", await fixture.UserIdAsync(email)));
        using (var browser = fixture.CreateBrowser())
        using (await fixture.SubmitPageFormAsync(browser, "/account/resend-confirmation", new Dictionary<string, string> { ["Email"] = email }))
        {
        }

        var mail = Assert.Single(await fixture.WaitForMailsAsync(email));
        var (link, token) = SecurityEmailFixture.LinkOf(mail);
        var second = await fixture.WaitForFinalDeliveryAsync(email, 1);
        Assert.Equal("Sent", second["Status"]);

        using var confirmBrowser = fixture.CreateBrowser();
        Assert.Contains("Your email address is confirmed", await fixture.ConfirmAsync(confirmBrowser, link, token), StringComparison.Ordinal);
    }

    [Fact]
    public void IdentityRegistersExactlyOneDispatcher_TheNotificationIntegration()
    {
        fixture.RequireAvailable();

        var dispatchers = fixture.Identity.Services.GetServices<ISecurityEmailDispatcher>().ToList();

        Assert.Equal("NotificationSecurityEmailDispatcher", Assert.Single(dispatchers).GetType().Name);
    }

    [Fact]
    public void TheDevelopmentMailSink_IsRefusedOutsideDevelopment_AndTheHostDoesNotStart()
    {
        fixture.RequireAvailable();
        using var factory = fixture.StartIdentity(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:DevelopmentMailSink:Enabled", "true");
        });

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Identity:DevelopmentMailSink must not be configured outside Development", failure.ToString(), StringComparison.Ordinal);
    }
}

/// <summary>A Notification that rejects Identity's links (a permanent <c>400</c>): Identity marks the delivery failed and never retries.</summary>
public sealed class NotificationRejectionTests(RejectingNotificationFixture fixture) : IClassFixture<RejectingNotificationFixture>
{
    [Fact]
    public async Task APermanentRejection_FailsTheDeliveryAtIdentity_WithoutRetry_AndSendsNothing()
    {
        fixture.RequireAvailable();
        var email = $"e2e-{Guid.NewGuid():N}@example.test";

        await fixture.RegisterAsync(email);

        var delivery = await fixture.WaitForFinalDeliveryAsync(email);
        Assert.Equal(("Failed", "rejected", 1), ((string?)delivery["Status"], (string?)delivery["ErrorCategory"], (int)delivery["AttemptCount"]!));
        Assert.Equal(new[] { 400 }, fixture.NotificationStatuses.TakeLast(1));
        Assert.Equal(0, await fixture.NotificationCountAsync((Guid)delivery["Id"]!));
        Assert.Empty(await fixture.MailsToAsync(email));
    }
}

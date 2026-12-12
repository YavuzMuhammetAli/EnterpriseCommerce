using System.Net;
using EnterpriseCommerce.Identity.Application.Accounts;

namespace EnterpriseCommerce.Identity.IntegrationTests.Protocol;

/// <summary>
/// The internal notification address API (IDENTITY_API_CONTRACT.md section 2.14, ADR-043 section 2): the service-token
/// authorization boundary, the four answers, and that the address is returned only for an active, confirmed account.
/// </summary>
public sealed class NotificationAddressApiTests(IdentityServerFixture identity) : IClassFixture<IdentityServerFixture>
{
    [Fact]
    public async Task OnlyAnAllowListedServiceClientWithTheRecipientsScope_MayRead()
    {
        identity.RequireAvailable();
        var email = await identity.CreateUserAsync();
        var userId = await identity.GetUserIdAsync(email);

        var userToken = (await identity.SignInAsync(identity.Merchant, email)).AccessToken!;
        var otherServiceToken = await identity.ServiceTokenAsync(identity.Service, "svc.inventory.reservations");
        var verificationToken = await identity.ServiceTokenAsync(identity.EmailVerifier, IdentityServerFixture.AccountVerificationScope);
        var lifecycleToken = await identity.ServiceTokenAsync(identity.AccountAdmin);
        var unlistedToken = await identity.ServiceTokenAsync(identity.UnlistedNotificationReader, IdentityServerFixture.NotificationRecipientsScope);
        var readerToken = await identity.ServiceTokenAsync(identity.NotificationReader, IdentityServerFixture.NotificationRecipientsScope);

        Assert.Equal(HttpStatusCode.Unauthorized, (await identity.CallNotificationAddressAsync(userId, null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await identity.CallNotificationAddressAsync(userId, "not-a-token")).Status);

        // A token for another service's audience is not a token for Identity at all.
        Assert.Equal(HttpStatusCode.Unauthorized, (await identity.CallNotificationAddressAsync(userId, otherServiceToken)).Status);

        // A user token: valid for Identity, never a recipients caller. The other internal scopes grant nothing here.
        Assert.Equal(HttpStatusCode.Forbidden, (await identity.CallNotificationAddressAsync(userId, userToken)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await identity.CallNotificationAddressAsync(userId, verificationToken)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await identity.CallNotificationAddressAsync(userId, lifecycleToken)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await identity.CallNotificationAddressAsync(userId, unlistedToken)).Status);

        // The recipients scope grants nothing else.
        Assert.Equal(HttpStatusCode.Forbidden, (await identity.CallAccountLifecycleAsync("disable", userId, readerToken)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await identity.CallEmailVerificationAsync(userId, readerToken, new { email })).Status);

        var (status, answer, headers) = await identity.CallNotificationAddressAsync(userId, readerToken);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Deliverable", answer.GetProperty("result").GetString());
        Assert.Equal(email, answer.GetProperty("email").GetString());
        Assert.True(headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task TheAddress_IsReturnedOnlyForAnActiveConfirmedAccount()
    {
        identity.RequireAvailable();
        var token = await identity.ServiceTokenAsync(identity.NotificationReader, IdentityServerFixture.NotificationRecipientsScope);

        var unconfirmed = await identity.CreateUserAsync(emailConfirmed: false);
        var (_, unverified, _) = await identity.CallNotificationAddressAsync(await identity.GetUserIdAsync(unconfirmed), token);
        Assert.Equal("Unverified", unverified.GetProperty("result").GetString());
        Assert.False(unverified.TryGetProperty("email", out _));
        Assert.DoesNotContain(unconfirmed, unverified.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var email = await identity.CreateUserAsync();
        var userId = await identity.GetUserIdAsync(email);
        await identity.DisableAsync(userId);
        var (_, inactive, _) = await identity.CallNotificationAddressAsync(userId, token);
        Assert.Equal("Inactive", inactive.GetProperty("result").GetString());
        Assert.False(inactive.TryGetProperty("email", out _));
        Assert.DoesNotContain(email, inactive.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var (notFound, _, _) = await identity.CallNotificationAddressAsync(Guid.NewGuid().ToString("D"), token);
        Assert.Equal(HttpStatusCode.NotFound, notFound);

        var (malformed, problem, _) = await identity.CallNotificationAddressAsync("not-a-guid", token);
        Assert.Equal(HttpStatusCode.BadRequest, malformed);
        Assert.True(problem.TryGetProperty("errors", out _));
    }
}

/// <summary>A database failure answers 503 and never an answer that could be read as an address.</summary>
public sealed class NotificationAddressAvailabilityTests(ControlledIdentityServerFixture identity) : IClassFixture<ControlledIdentityServerFixture>
{
    [Fact]
    public async Task AnUnavailableDatabase_Answers503()
    {
        identity.RequireAvailable();
        var token = await identity.ServiceTokenAsync(identity.NotificationReader, IdentityServerFixture.NotificationRecipientsScope);
        var userId = await identity.GetUserIdAsync(await identity.CreateUserAsync());

        using (identity.Transactions.FailOperation(ResolveNotificationAddressHandler.Operation))
        {
            var (status, body, _) = await identity.CallNotificationAddressAsync(userId, token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.False(body.TryGetProperty("result", out _));
        }

        Assert.Equal(HttpStatusCode.OK, (await identity.CallNotificationAddressAsync(userId, token)).Status);
    }
}

/// <summary>The answer carries an address; it never reaches the logs.</summary>
public sealed class NotificationAddressLogTests(LogCapturingIdentityServerFixture identity) : IClassFixture<LogCapturingIdentityServerFixture>
{
    [Fact]
    public async Task TheLookup_NeverLogsTheAddress()
    {
        identity.RequireAvailable();
        var token = await identity.ServiceTokenAsync(identity.NotificationReader, IdentityServerFixture.NotificationRecipientsScope);
        var email = await identity.CreateUserAsync();
        var userId = await identity.GetUserIdAsync(email);

        Assert.Equal(HttpStatusCode.OK, (await identity.CallNotificationAddressAsync(userId, token)).Status);

        Assert.Contains(identity.Sink.Events, e => e.Contains("Notification address lookup", StringComparison.Ordinal));
        Assert.DoesNotContain(identity.Sink.Events, e => e.Contains(email, StringComparison.OrdinalIgnoreCase)
            && e.Contains("notification", StringComparison.OrdinalIgnoreCase));
    }
}

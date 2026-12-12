using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EnterpriseCommerce.TenantMerchant.Domain.Memberships;
using EnterpriseCommerce.TenantMerchant.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace EnterpriseCommerce.TenantMerchant.IntegrationTests.Api;

/// <summary>
/// The internal notification recipients API for Notification (ADR-043 section 3, TENANT_MERCHANT_API_CONTRACT.md section
/// 3.4): who is listed, its own policy (independent of provisioning and verification), the empty allow-list, and the
/// answers.
/// </summary>
public sealed class NotificationRecipientsTests(TenantMerchantApiFixture fixture) : IClassFixture<TenantMerchantApiFixture>
{
    private const string Scope = "svc.tenant-merchant.notification-recipients";

    private static readonly TokenSpec Caller = new()
    {
        Subject = TenantMerchantApiFixture.RecipientsClient,
        ClientId = TenantMerchantApiFixture.RecipientsClient,
        Scope = Scope,
    };

    public static TheoryData<string, TokenSpec> TokensRejectedByThePolicy() => new()
    {
        { "the provisioning client with the provisioning scope", new TokenSpec() },
        { "the provisioning client with the recipients scope", new TokenSpec { Scope = Scope } },
        { "the verifier with the verification scope", new TokenSpec { Subject = TenantMerchantApiFixture.VerifierClient, ClientId = TenantMerchantApiFixture.VerifierClient, Scope = "svc.tenant-merchant.membership-verification" } },
        { "the verifier with the recipients scope", Caller with { Subject = TenantMerchantApiFixture.VerifierClient, ClientId = TenantMerchantApiFixture.VerifierClient } },
        { "the caller with the verification scope", Caller with { Scope = "svc.tenant-merchant.membership-verification" } },
        { "the caller with the provisioning scope", Caller with { Scope = TestTokenIssuer.ProvisioningScope } },
        { "the caller without a scope", Caller with { Scope = null } },
        { "sub differs from client_id", Caller with { Subject = "someone" } },
        { "principal type user", Caller with { PrincipalType = "user" } },
        { "merchant user token", TokenSpec.User("owner-nr") },
        { "merchant user token carrying the scope", TokenSpec.User("owner-nr") with { Scope = Scope, Audiences = ["ec-merchant", "tenant-merchant-api"] } },
    };

    [Fact]
    public async Task ActiveOwnersAndAdmins_AreListed_WithOnlyTheirSubjectAndRole()
    {
        fixture.RequireAvailable();
        var tenantId = await fixture.ProvisionTenantAsync($"nr-list-{Suffix()}", "owner-nr-1");
        await fixture.SeedMemberAsync(tenantId, "owner-nr-1b", MerchantRole.MerchantOwner);
        await fixture.SeedMemberAsync(tenantId, "admin-nr-1", MerchantRole.MerchantAdmin);
        await fixture.SeedMemberAsync(tenantId, "staff-nr-1", MerchantRole.MerchantStaff);
        await fixture.SeedMemberAsync(tenantId, "suspended-nr-1", MerchantRole.MerchantAdmin, MembershipStatus.Suspended);
        await fixture.SeedMemberAsync(tenantId, "removed-nr-1", MerchantRole.MerchantAdmin, MembershipStatus.Removed);

        using var response = await SendAsync(fixture.Tokens.CreateToken(Caller), tenantId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["recipients", "tenantId"], body.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(tenantId, body.RootElement.GetProperty("tenantId").GetGuid());
        var recipients = body.RootElement.GetProperty("recipients").EnumerateArray().ToList();
        Assert.All(recipients, recipient => Assert.Equal(["role", "subjectId"], recipient.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)));
        Assert.Equal(
            [("owner-nr-1", "MerchantOwner"), ("owner-nr-1b", "MerchantOwner"), ("admin-nr-1", "MerchantAdmin")],
            recipients.Select(recipient => (recipient.GetProperty("subjectId").GetString(), recipient.GetProperty("role").GetString())));
    }

    [Fact]
    public async Task AnotherTenantsMembers_AreNeverListed()
    {
        fixture.RequireAvailable();
        var tenantId = await fixture.ProvisionTenantAsync($"nr-mine-{Suffix()}", "owner-nr-2");
        var otherId = await fixture.ProvisionTenantAsync($"nr-other-{Suffix()}", "owner-nr-3");
        await fixture.SeedMemberAsync(otherId, "admin-nr-3", MerchantRole.MerchantAdmin);

        using var response = await SendAsync(fixture.Tokens.CreateToken(Caller), tenantId);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["owner-nr-2"], body.RootElement.GetProperty("recipients").EnumerateArray().Select(recipient => recipient.GetProperty("subjectId").GetString()));
    }

    [Fact]
    public async Task TheAnswer_IsNeverCached()
    {
        fixture.RequireAvailable();
        var tenantId = await fixture.ProvisionTenantAsync($"nr-live-{Suffix()}", "owner-nr-4");
        await fixture.SeedMemberAsync(tenantId, "admin-nr-4", MerchantRole.MerchantAdmin);
        Assert.Equal(["owner-nr-4", "admin-nr-4"], await SubjectsAsync(tenantId));

        var membershipId = await fixture.MembershipIdAsync(tenantId, "admin-nr-4");
        using (var suspend = await fixture.SendAsUserAsync("owner-nr-4", HttpMethod.Post, $"/api/v1/tenants/{tenantId}/memberships/{membershipId}/suspend"))
        {
            Assert.Equal(HttpStatusCode.OK, suspend.StatusCode);
        }

        Assert.Equal(["owner-nr-4"], await SubjectsAsync(tenantId));
    }

    [Fact]
    public async Task AnUnknownTenant_Is404_AndNoStore()
    {
        fixture.RequireAvailable();

        using var response = await SendAsync(fixture.Tokens.CreateToken(Caller), Guid.CreateVersion7());

        using var problem = await ProvisioningApiTests.AssertProblemAsync(response, HttpStatusCode.NotFound, "tenant-not-found");
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [MemberData(nameof(TokensRejectedByThePolicy))]
    public async Task OtherCallers_Are403(string reason, TokenSpec spec)
    {
        fixture.RequireAvailable();

        using var response = await SendAsync(fixture.Tokens.CreateToken(spec), Guid.CreateVersion7());

        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{reason}: {response.StatusCode}");
    }

    [Fact]
    public async Task TheRecipientsClient_CanNeitherProvisionNorVerify()
    {
        fixture.RequireAvailable();
        using var client = fixture.CreateClient(fixture.Tokens.CreateToken(Caller));

        using var provision = await TenantMerchantApiFixture.ProvisionAsync(
            client, new { slug = $"nr-prov-{Suffix()}", displayName = "x", ownerSubjectId = "owner-x", actorReference = "a" });
        using var verify = await client.PostAsJsonAsync(
            $"/internal/v1/tenants/{Guid.CreateVersion7()}/membership-verifications", new { subjectId = "anyone" }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, provision.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, verify.StatusCode);
    }

    [Fact]
    public async Task MissingOrForeignTokens_Are401()
    {
        fixture.RequireAvailable();

        using var anonymous = await SendAsync(null, Guid.CreateVersion7());
        using var foreign = await SendAsync(fixture.Tokens.CreateToken(Caller with { Audiences = ["identity-api"] }), Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, foreign.StatusCode);
    }

    [Fact]
    public async Task AFullyScopedServiceToken_OfAClientOutsideTheAllowList_Is403()
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateFactory(
            fixture.Database.ConnectionString,
            builder => builder.UseSetting("TenantMerchant:NotificationRecipients:AllowedClientIds:0", "svc-someone-else"));
        using var client = TenantMerchantApiFixture.CreateClient(factory, fixture.Tokens.CreateToken(Caller));

        using var response = await client.GetAsync($"/internal/v1/tenants/{Guid.CreateVersion7()}/notification-recipients", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("svc-")]
    [InlineData("bff-merchant")]
    [InlineData("")]
    public async Task AnAllowListEntryThatIsNotASvcClient_RefusesTheStartup(string entry)
    {
        fixture.RequireAvailable();
        await using var factory = fixture.CreateFactory(
            fixture.Database.ConnectionString,
            builder => builder.UseSetting("TenantMerchant:NotificationRecipients:AllowedClientIds:1", entry));

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("AllowedClientIds", exception.ToString(), StringComparison.Ordinal);
    }

    private async Task<string?[]> SubjectsAsync(Guid tenantId)
    {
        using var response = await SendAsync(fixture.Tokens.CreateToken(Caller), tenantId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return [.. body.RootElement.GetProperty("recipients").EnumerateArray().Select(recipient => recipient.GetProperty("subjectId").GetString())];
    }

    private async Task<HttpResponseMessage> SendAsync(string? token, Guid tenantId)
    {
        using var client = fixture.CreateClient(token);
        return await client.GetAsync($"/internal/v1/tenants/{tenantId}/notification-recipients", TestContext.Current.CancellationToken);
    }

    private static string Suffix() => Guid.NewGuid().ToString("N")[..10];
}

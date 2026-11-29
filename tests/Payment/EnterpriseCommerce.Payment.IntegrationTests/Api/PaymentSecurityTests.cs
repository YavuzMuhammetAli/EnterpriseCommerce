using System.Net;
using EnterpriseCommerce.Payment.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Payment.IntegrationTests.Api;

/// <summary>
/// Authentication and authorization (PAYMENT_API_CONTRACT.md section 2, ADR-034 section 2): only the allow-listed
/// service client with the scope creates payments, only the payer Order named reads one, and the two kinds of token
/// are never interchangeable.
/// </summary>
public sealed class PaymentSecurityTests(PaymentApiFixture fixture) : IClassFixture<PaymentApiFixture>
{
    [Fact]
    public async Task WithoutAToken_EveryEndpointAnswers401()
    {
        fixture.RequireAvailable();

        using var create = await fixture.SendWithTokenAsync(null, HttpMethod.Post, "/internal/v1/payments", PaymentApiFixture.NewRequest("c"));
        using var read = await fixture.SendWithTokenAsync(null, HttpMethod.Get, $"/api/v1/payments/{Guid.CreateVersion7()}");

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (create.StatusCode, read.StatusCode));
    }

    public static TheoryData<string, string, string> RefusedServiceTokens() => new()
    {
        { "svc-inventory", PaymentApiFixture.Scope, PaymentApiFixture.ServiceAudience },
        { PaymentApiFixture.OrderClient, "svc.inventory.reservations", PaymentApiFixture.ServiceAudience },
    };

    [Theory]
    [MemberData(nameof(RefusedServiceTokens))]
    public async Task AServiceClientOutsideTheAllowListOrScope_CannotCreate(string client, string scope, string audience)
    {
        fixture.RequireAvailable();
        var body = PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer());

        using var response = await fixture.CreateAsync(body, token: fixture.ServiceToken(client, scope, audience));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Payments WHERE OrderId = @order", ("@order", (Guid)body["orderId"]!)));
    }

    [Fact]
    public async Task AnotherAudience_IsNotAuthenticated()
    {
        fixture.RequireAvailable();

        using var response = await fixture.CreateAsync(PaymentApiFixture.NewRequest("c"), token: fixture.ServiceToken(audience: "inventory-api"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ACustomerToken_CannotCreate_AndAServiceToken_CannotReadAsACustomer()
    {
        fixture.RequireAvailable();
        var customer = PaymentApiFixture.NewCustomer();
        var id = await fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(customer));

        using var create = await fixture.CreateAsync(PaymentApiFixture.NewRequest(customer), token: fixture.CustomerToken(customer));
        using var read = await fixture.SendWithTokenAsync(fixture.ServiceToken(), HttpMethod.Get, $"/api/v1/payments/{id}");

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (create.StatusCode, read.StatusCode));
    }

    [Fact]
    public async Task TheCustomer_ReadsTheirOwnPayment_WithItsPublicHistory()
    {
        fixture.RequireAvailable();
        var customer = PaymentApiFixture.NewCustomer();
        using var created = await fixture.CreateAsync(PaymentApiFixture.NewRequest(customer, "sim-timeout-approve"));
        var id = (await PaymentApiFixture.ReadAsync(created)).GetProperty("id").GetGuid();
        await fixture.SettleAsync(id);

        using var response = await fixture.SendWithTokenAsync(fixture.CustomerToken(customer), HttpMethod.Get, $"/api/v1/payments/{id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var payment = await PaymentApiFixture.ReadAsync(response);
        Assert.Equal($"\"{payment.GetProperty("version").GetInt32()}\"", response.Headers.ETag?.Tag);
        Assert.Equal("Succeeded", payment.GetProperty("status").GetString());
        Assert.Equal(["Processing", "Succeeded"], payment.GetProperty("history").EnumerateArray().Select(change => change.GetProperty("status").GetString()));

        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        foreach (var hidden in new[] { "sim-timeout-approve", "sim_ch_", "charge-", "svc-order", customer, "Unresolved", "idempotency" })
        {
            Assert.DoesNotContain(hidden, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task AnotherCustomersPayment_IsNotFound_LikeAnUnknownOne()
    {
        fixture.RequireAvailable();
        var id = await fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(PaymentApiFixture.NewCustomer()));
        var intruder = fixture.CustomerToken(PaymentApiFixture.NewCustomer());

        using var other = await fixture.SendWithTokenAsync(intruder, HttpMethod.Get, $"/api/v1/payments/{id}");
        using var unknown = await fixture.SendWithTokenAsync(intruder, HttpMethod.Get, $"/api/v1/payments/{Guid.CreateVersion7()}");

        var otherProblem = await PaymentApiFixture.AssertProblemAsync(other, HttpStatusCode.NotFound, "payment-not-found");
        var unknownProblem = await PaymentApiFixture.AssertProblemAsync(unknown, HttpStatusCode.NotFound, "payment-not-found");
        Assert.Equal(otherProblem.GetProperty("title").GetString(), unknownProblem.GetProperty("title").GetString());
    }

    [Fact]
    public async Task ACustomerTokenWithForgedClaims_StillReadsOnlyByItsSubject()
    {
        fixture.RequireAvailable();
        var owner = PaymentApiFixture.NewCustomer();
        var id = await fixture.CreatePaymentAsync(PaymentApiFixture.NewRequest(owner));
        var forged = fixture.Tokens.CreateToken(new TokenSpec
        {
            Subject = PaymentApiFixture.NewCustomer(),
            ExtraClaims = new Dictionary<string, object> { ["customer_subject"] = owner, ["role"] = "Admin", ["tenant_id"] = Guid.NewGuid().ToString() },
        });

        using var response = await fixture.SendWithTokenAsync(forged, HttpMethod.Get, $"/api/v1/payments/{id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TheHealthEndpoints_AreAnonymous_AndReadinessNeedsTheMigratedDatabase()
    {
        fixture.RequireAvailable();

        using var live = await fixture.SendWithTokenAsync(null, HttpMethod.Get, "/health/live");
        using var ready = await fixture.SendWithTokenAsync(null, HttpMethod.Get, "/health/ready");

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (live.StatusCode, ready.StatusCode));
        Assert.Equal("Healthy", await ready.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}

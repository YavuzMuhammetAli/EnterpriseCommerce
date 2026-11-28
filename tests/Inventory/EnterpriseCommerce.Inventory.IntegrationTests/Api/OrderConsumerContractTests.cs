using System.Net;
using System.Text.Json;
using EnterpriseCommerce.Inventory.IntegrationTests.Infrastructure;

namespace EnterpriseCommerce.Inventory.IntegrationTests.Api;

/// <summary>
/// The reservation behaviour Order's checkout saga depends on (ADR-031 section 6, INVENTORY_API_CONTRACT.md section 7),
/// on the real host and SQL Server. Order sends one identical request per order with the key and reference
/// <c>order-{orderId}</c>, learns an unknown outcome by sending it again, and compensates by releasing. A change that
/// breaks one of these assertions breaks checkout recovery, and needs a contract change first.
/// </summary>
public sealed class OrderConsumerContractTests(InventoryApiFixture fixture) : IClassFixture<InventoryApiFixture>
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/inventory/";

    [Fact]
    public async Task TheOrdersRequest_CreatesOneReservation_WithEveryFieldOrderRecords()
    {
        fixture.RequireAvailable();
        var (tenantId, variants, key) = await SetUpAsync(10, 10);

        using var response = await CreateAsync(tenantId, key, variants, 900);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var reservation = await InventoryApiFixture.ReadAsync(response);
        Assert.True(Guid.TryParseExact(reservation.GetProperty("id").GetString(), "D", out _));
        Assert.Equal(("Active", key, 1L), (reservation.GetProperty("status").GetString(), reservation.GetProperty("reference").GetString(), reservation.GetProperty("version").GetInt64()));
        Assert.Equal(TimeSpan.FromSeconds(900), reservation.GetProperty("expiresAt").GetDateTimeOffset() - reservation.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(
            variants.Select(variant => (variant, 2)).Order(),
            reservation.GetProperty("lines").EnumerateArray().Select(line => (line.GetProperty("variantId").GetGuid(), line.GetProperty("quantity").GetInt32())).Order());
        Assert.All(reservation.GetProperty("lines").EnumerateArray(), line => Assert.True(Guid.TryParseExact(line.GetProperty("inventoryItemId").GetString(), "D", out _)));
    }

    [Fact]
    public async Task TheIdenticalRequestAgain_ReturnsTheSameReservationInItsCurrentState()
    {
        // ADR-031 section 6: a lost answer is recovered by sending the identical request; the replay never reserves twice.
        fixture.RequireAvailable();
        var (tenantId, variants, key) = await SetUpAsync(10, 10);
        using var created = await CreateAsync(tenantId, key, variants, 900);
        var id = (await InventoryApiFixture.ReadAsync(created)).GetProperty("id").GetGuid();

        using (var replay = await CreateAsync(tenantId, key, [.. variants.Reverse()], 900))
        {
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal((id, "Active"), Identity(await InventoryApiFixture.ReadAsync(replay)));
        }

        using (var release = await ReleaseAsync(tenantId, id))
        {
            Assert.Equal(HttpStatusCode.OK, release.StatusCode);
        }

        using (var afterRelease = await CreateAsync(tenantId, key, variants, 900))
        {
            Assert.Equal(HttpStatusCode.OK, afterRelease.StatusCode);
            Assert.Equal((id, "Released"), Identity(await InventoryApiFixture.ReadAsync(afterRelease)));
        }

        Assert.Equal(1, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM Reservations WHERE TenantId = '{tenantId}'"));
    }

    [Fact]
    public async Task TheSameKeyWithAnotherLifetime_IsIdempotencyKeyReused()
    {
        // Order persists expiresInSeconds with the order, so every attempt sends it unchanged.
        fixture.RequireAvailable();
        var (tenantId, variants, key) = await SetUpAsync(10);
        using (var created = await CreateAsync(tenantId, key, variants, 900))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        using var other = await CreateAsync(tenantId, key, variants, 600);

        await InventoryApiFixture.AssertProblemAsync(other, HttpStatusCode.UnprocessableEntity, "idempotency-key-reused");
    }

    [Fact]
    public async Task TheDefinitiveRefusals_HaveTheTypesOrderMapsToAFailedCheckout()
    {
        fixture.RequireAvailable();
        var (tenantId, variants, key) = await SetUpAsync(1);

        using (var insufficient = await CreateAsync(tenantId, key, variants, 900))
        {
            Assert.Equal(TypeBase + "insufficient-stock", (await InventoryApiFixture.AssertProblemAsync(insufficient, HttpStatusCode.Conflict, "insufficient-stock")).GetProperty("type").GetString());
        }

        using var unknown = await CreateAsync(tenantId, NewKey(), [Guid.CreateVersion7()], 900);
        await InventoryApiFixture.AssertProblemAsync(unknown, HttpStatusCode.UnprocessableEntity, "inventory-item-not-found");
        Assert.Equal(0, await fixture.Database.ScalarAsync<int>($"SELECT COUNT(*) FROM Reservations WHERE TenantId = '{tenantId}'"));
    }

    [Fact]
    public async Task Release_IsIdempotent_AndAnOverdueReservationReleasesAsExpired()
    {
        fixture.RequireAvailable();
        var (tenantId, variants, key) = await SetUpAsync(10);
        using var created = await CreateAsync(tenantId, key, variants, 900);
        var id = (await InventoryApiFixture.ReadAsync(created)).GetProperty("id").GetGuid();

        foreach (var _ in new[] { 1, 2 })
        {
            using var release = await ReleaseAsync(tenantId, id);
            Assert.Equal(HttpStatusCode.OK, release.StatusCode);
            var released = await InventoryApiFixture.ReadAsync(release);
            Assert.Equal(("Released", 2L), (released.GetProperty("status").GetString(), released.GetProperty("version").GetInt64()));
        }

        using var overdue = await CreateAsync(tenantId, NewKey(), [await AddItemAsync(tenantId, 10)], 900);
        var overdueId = (await InventoryApiFixture.ReadAsync(overdue)).GetProperty("id").GetGuid();
        await fixture.Database.ExecuteAsync($"UPDATE Reservations SET CreatedAt = DATEADD(MINUTE, -30, SYSUTCDATETIME()), ExpiresAt = DATEADD(MINUTE, -15, SYSUTCDATETIME()) WHERE Id = '{overdueId}'");

        using var lazy = await ReleaseAsync(tenantId, overdueId);
        Assert.Equal(HttpStatusCode.OK, lazy.StatusCode);
        Assert.Equal("Expired", (await InventoryApiFixture.ReadAsync(lazy)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task AnUnknownReservation_IsReservationNotFound()
    {
        fixture.RequireAvailable();
        var tenantId = fixture.NewTenant(out _, out _, out _);

        using var release = await ReleaseAsync(tenantId, Guid.CreateVersion7());

        await InventoryApiFixture.AssertProblemAsync(release, HttpStatusCode.NotFound, "reservation-not-found");
    }

    [Fact]
    public async Task AnExpiry_PublishesReservationExpired_WithTheOrdersReference()
    {
        // ADR-033 section 6: Order finds its order from the event's reference and tenant.
        fixture.RequireAvailable();
        var (tenantId, variants, key) = await SetUpAsync(10);
        using var created = await CreateAsync(tenantId, key, variants, 900);
        var id = (await InventoryApiFixture.ReadAsync(created)).GetProperty("id").GetGuid();
        await fixture.Database.ExecuteAsync($"UPDATE Reservations SET CreatedAt = DATEADD(MINUTE, -30, SYSUTCDATETIME()), ExpiresAt = DATEADD(MINUTE, -15, SYSUTCDATETIME()) WHERE Id = '{id}'");
        using (var lazy = await ReleaseAsync(tenantId, id))
        {
            Assert.Equal(HttpStatusCode.OK, lazy.StatusCode);
        }

        var envelope = await fixture.Database.ScalarAsync<string>($"SELECT Envelope FROM OutboxMessages WHERE EventType = 'ReservationExpired' AND MessageKey = '{tenantId}'");
        using var document = JsonDocument.Parse(envelope);
        var root = document.RootElement;
        Assert.Equal((id.ToString("D"), tenantId.ToString("D")), (root.GetProperty("aggregateId").GetString(), root.GetProperty("tenantId").GetString()));
        Assert.Equal((key, "Expired", 2L), (root.GetProperty("payload").GetProperty("reference").GetString(), root.GetProperty("payload").GetProperty("status").GetString(), root.GetProperty("payload").GetProperty("reservationVersion").GetInt64()));
    }

    private async Task<(Guid TenantId, Guid[] Variants, string Key)> SetUpAsync(int onHand, int? secondOnHand = null)
    {
        var tenant = fixture.NewTenant(out var owner, out _, out _);
        _owners[tenant] = owner;
        var variants = new List<Guid> { await AddItemAsync(tenant, onHand) };
        if (secondOnHand is { } second)
        {
            variants.Add(await AddItemAsync(tenant, second));
        }

        return (tenant, [.. variants], NewKey());
    }

    private async Task<Guid> AddItemAsync(Guid tenantId, int onHand) =>
        (await fixture.CreateItemAsync(tenantId, _owners[tenantId], onHand)).GetProperty("variantId").GetGuid();

    private static string NewKey() => $"order-{Guid.CreateVersion7():D}";

    private readonly Dictionary<Guid, string> _owners = [];

    private Task<HttpResponseMessage> CreateAsync(Guid tenantId, string key, Guid[] variants, int expiresInSeconds) =>
        fixture.SendAsync(
            fixture.ServiceToken(),
            HttpMethod.Post,
            $"/internal/v1/inventory/tenants/{tenantId}/reservations",
            new { lines = variants.Select(variant => new { variantId = variant, quantity = 2 }).ToArray(), reference = key, expiresInSeconds },
            InventoryApiFixture.Key(key));

    private Task<HttpResponseMessage> ReleaseAsync(Guid tenantId, Guid reservationId) =>
        fixture.SendAsync(fixture.ServiceToken(), HttpMethod.Post, $"/internal/v1/inventory/tenants/{tenantId}/reservations/{reservationId}/release");

    private static (Guid, string) Identity(JsonElement reservation) => (reservation.GetProperty("id").GetGuid(), reservation.GetProperty("status").GetString()!);
}

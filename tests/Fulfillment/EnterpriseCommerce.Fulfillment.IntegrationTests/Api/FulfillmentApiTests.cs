using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EnterpriseCommerce.Fulfillment.IntegrationTests.Infrastructure;
using EnterpriseCommerce.Fulfillment.UnitTests.Infrastructure;

namespace EnterpriseCommerce.Fulfillment.IntegrationTests.Api;

/// <summary>
/// The Fulfillment HTTP API (FULFILLMENT_API_CONTRACT.md) end to end: real RS256 <c>at+jwt</c> tokens validated by the
/// service's own JWT bearer schemes, the real membership verifier against a stubbed Tenant &amp; Merchant over HTTP, and
/// a real SQL Server. Fulfillments are created the production way: an <c>OrderConfirmed</c> intake, Order's snapshot, and
/// one worker cycle.
/// </summary>
public sealed class FulfillmentApiTests(FulfillmentApiFixture fixture) : IClassFixture<FulfillmentApiFixture>
{
    private const string Base = "/api/v1/fulfillment/tenants/";
    private const string TypeBase = "https://errors.enterprisecommerce.example/fulfillment/";

    // ---- authentication ----

    [Fact]
    public async Task WithoutAToken_BothRouteGroupsAnswer401()
    {
        fixture.RequireAvailable();
        var (tenant, id, orderId, _) = await CreateAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/preparation", null, ifMatch: "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, $"/api/v1/fulfillment/orders/{orderId}", null)).StatusCode);
    }

    public static TheoryData<string> WrongTokens() => ["customer-on-merchant", "merchant-on-customer", "foreign-audience", "expired", "unknown-key", "other-issuer", "not-at-jwt"];

    [Theory]
    [MemberData(nameof(WrongTokens))]
    public async Task AWrongAudienceOrInvalidToken_Answers401_OnBothRouteGroups(string kind)
    {
        fixture.RequireAvailable();
        var (tenant, id, orderId, customer) = await CreateAsync();
        var (path, token) = kind switch
        {
            "customer-on-merchant" => ($"{Base}{tenant}/fulfillments/{id}", fixture.CustomerToken("someone")),
            "merchant-on-customer" => ($"/api/v1/fulfillment/orders/{orderId}", fixture.MerchantToken(customer)),
            "foreign-audience" => ($"{Base}{tenant}/fulfillments/{id}", fixture.Tokens.CreateToken(TokenSpec.User("someone") with { Audiences = ["tenant-merchant-api"] })),
            "expired" => ($"{Base}{tenant}/fulfillments/{id}", fixture.Tokens.CreateToken(TokenSpec.User("someone") with { ExpiresIn = TimeSpan.FromMinutes(-10) })),
            "unknown-key" => ($"{Base}{tenant}/fulfillments/{id}", fixture.Tokens.CreateToken(TokenSpec.User("someone") with { SignWithUnknownKey = true })),
            "other-issuer" => ($"{Base}{tenant}/fulfillments/{id}", fixture.Tokens.CreateToken(TokenSpec.User("someone") with { Issuer = "https://evil.test/" })),
            _ => ($"{Base}{tenant}/fulfillments/{id}", fixture.Tokens.CreateToken(TokenSpec.User("someone") with { TokenType = "JWT" })),
        };

        using var response = await SendAsync(HttpMethod.Get, path, token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("merchant")]
    [InlineData("customer")]
    public async Task AServiceTokenOfTheRoutesAudience_Answers403(string group)
    {
        fixture.RequireAvailable();
        var (tenant, id, orderId, _) = await CreateAsync();
        var (path, audience) = group == "merchant"
            ? ($"{Base}{tenant}/fulfillments/{id}", TestTokenIssuer.MerchantAudience)
            : ($"/api/v1/fulfillment/orders/{orderId}", TestTokenIssuer.CustomerAudience);

        using var response = await SendAsync(HttpMethod.Get, path, fixture.Tokens.CreateToken(new TokenSpec { Audiences = [audience] }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AForgedRoleOrTenantClaim_GrantsNothing()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var token = fixture.Tokens.CreateToken(TokenSpec.User("not-a-member") with
        {
            ExtraClaims = new Dictionary<string, object> { ["role"] = "MerchantOwner", ["tenant_id"] = tenant.ToString("D") },
        });

        using var response = await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{id}", token);

        await AssertProblemAsync(response, HttpStatusCode.NotFound, "tenant-not-found");
    }

    // ---- the role matrix ----

    private static readonly string[] Endpoints =
        ["list", "detail", "history", "preparation", "packing", "shipment", "tracking", "dispatch", "delivery"];

    public static TheoryData<string, string> RoleMatrix()
    {
        var data = new TheoryData<string, string>();
        foreach (var role in new[] { "MerchantOwner", "MerchantAdmin", "MerchantStaff", "MerchantViewer", "inactive" })
        {
            foreach (var endpoint in Endpoints)
            {
                data.Add(role, endpoint);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RoleMatrix))]
    public async Task EveryEndpoint_FollowsTheRolePermissionTable(string role, string endpoint)
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var subject = $"matrix-{role}-{Guid.NewGuid():N}";
        if (role != "inactive")
        {
            fixture.Order.SetMember(tenant, subject, role);
        }

        using var response = await CallAsync(endpoint, tenant, id, fixture.MerchantToken(subject));

        var allowed = role switch
        {
            "MerchantOwner" or "MerchantAdmin" => true,
            "MerchantStaff" => endpoint != "delivery",
            _ => false,
        };
        if (role == "inactive")
        {
            await AssertProblemAsync(response, HttpStatusCode.NotFound, "tenant-not-found");
        }
        else if (!allowed)
        {
            await AssertProblemAsync(response, HttpStatusCode.Forbidden, "permission-denied");
            Assert.Equal(1L, await Version(id));
        }
        else
        {
            // Authorized: whatever the state machine says, it is neither a role nor a tenant refusal.
            Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.NotEqual(HttpStatusCode.NotFound, response.StatusCode);
            Assert.NotEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
    }

    [Fact]
    public async Task ADeniedRepeat_DoesNotSkipAuthorization()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/preparation", fixture.MerchantToken(owner), ifMatch: "\"1\"")).StatusCode);
        var (admin, staff) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        fixture.Order.SetMember(tenant, admin, "MerchantAdmin");
        fixture.Order.SetMember(tenant, staff, "MerchantStaff");
        await Advance(tenant, id, admin, "packing", "\"2\"");
        await PutShipment(tenant, id, admin, "\"3\"");
        await Advance(tenant, id, admin, "dispatch", "\"4\"");
        await Advance(tenant, id, admin, "delivery", "\"5\"");

        // A repeat of the delivery by a staff member is refused: authorization comes first.
        using var denied = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/delivery", fixture.MerchantToken(staff), ifMatch: "\"5\"");
        using var repeat = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/delivery", fixture.MerchantToken(admin), ifMatch: "\"1\"");

        await AssertProblemAsync(denied, HttpStatusCode.Forbidden, "permission-denied");
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
    }

    // ---- tenant scoping ----

    [Fact]
    public async Task AnotherTenantsFulfillment_IsNotFound_UnderYourTenant_AndYourTenantIsNotVisibleToOutsiders()
    {
        fixture.RequireAvailable();
        var (tenantA, idA, _, _) = await CreateAsync();
        var (tenantB, idB, _, _) = await CreateAsync();
        var ownerB = await Owner(tenantB);

        // Tenant B's owner asks tenant B for tenant A's fulfillment: a 404 that names the fulfillment.
        foreach (var endpoint in new[] { "detail", "history", "preparation", "packing", "dispatch", "delivery" })
        {
            using var response = await CallAsync(endpoint, tenantB, idA, fixture.MerchantToken(ownerB));
            await AssertProblemAsync(response, HttpStatusCode.NotFound, "fulfillment-not-found");
        }

        // The same owner against tenant A, where they have no membership: the tenant does not exist for them.
        using var outsider = await SendAsync(HttpMethod.Get, $"{Base}{tenantA}/fulfillments/{idA}", fixture.MerchantToken(ownerB));
        await AssertProblemAsync(outsider, HttpStatusCode.NotFound, "tenant-not-found");

        // Their own list shows only their own.
        using var list = await SendAsync(HttpMethod.Get, $"{Base}{tenantB}/fulfillments", fixture.MerchantToken(ownerB));
        var items = (await ReadAsync(list))["items"]!.AsArray();
        Assert.Equal([idB.ToString("D")], items.Select(item => item!["id"]!.GetValue<string>()));
        Assert.Equal(1L, await Version(idA));
        Assert.Equal("Pending", await Status(idA));
    }

    // ---- reads ----

    [Fact]
    public async Task TheMerchantRepresentation_FollowsTheContract_WithAnETag_NoStore_AndNoPrivateData()
    {
        fixture.RequireAvailable();
        var (tenant, id, orderId, customer) = await CreateAsync(lines: 2);
        var owner = await Owner(tenant);

        using var response = await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{id}", fixture.MerchantToken(owner), correlationId: "corr-read-1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"1\"", response.Headers.ETag?.ToString());
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("corr-read-1", response.Headers.GetValues("X-Correlation-ID").Single());
        Assert.Equal("corr-read-1", fixture.Order.LastMembershipCorrelationId);
        var body = await ReadAsync(response);
        Assert.Equal((id.ToString("D"), tenant.ToString("D"), orderId.ToString("D"), "Pending", 1, 2), (
            body["id"]!.GetValue<string>(), body["tenantId"]!.GetValue<string>(), body["orderId"]!.GetValue<string>(),
            body["status"]!.GetValue<string>(), body["version"]!.GetValue<int>(), body["lineCount"]!.GetValue<int>()));
        Assert.Null(body["shipment"]);
        Assert.False(body["interventionRequired"]!.GetValue<bool>());
        Assert.Equal(["lineNumber", "productId", "variantId", "sku", "name", "options", "quantity"], body["lines"]![0]!.AsObject().Select(property => property.Key));
        var text = body.ToJsonString();
        Assert.DoesNotContain(customer, text, StringComparison.Ordinal);
        Assert.DoesNotContain("customerSubject", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("price", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(owner, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheList_IsOldestFirst_Filtered_AndPaged()
    {
        fixture.RequireAvailable();
        var tenant = fixture.NewTenant(out var owner, out _, out _);
        var created = new List<Guid>();
        var orders = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var (_, id, orderId, _) = await CreateAsync(tenant);
            created.Add(id);
            orders.Add(orderId);
        }

        await Advance(tenant, created[1], owner, "preparation", "\"1\"");
        var token = fixture.MerchantToken(owner);

        var all = await ReadAsync(await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments", token));
        var paged = await ReadAsync(await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments?pageSize=2&page=2", token));
        var byStatus = await ReadAsync(await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments?status=Preparing", token));
        var byOrder = await ReadAsync(await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments?orderId={orders[2]}", token));

        Assert.Equal(created.Select(id => id.ToString("D")), all["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
        Assert.Equal((1, 20, 3L), (all["page"]!.GetValue<int>(), all["pageSize"]!.GetValue<int>(), all["totalCount"]!.GetValue<long>()));
        Assert.Equal([created[2].ToString("D")], paged["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
        Assert.Equal(3L, paged["totalCount"]!.GetValue<long>());
        Assert.Equal([created[1].ToString("D")], byStatus["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
        Assert.Equal([created[2].ToString("D")], byOrder["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()));
        Assert.Equal(["id", "orderId", "orderNumber", "version", "status", "lineCount", "carrierName", "trackingReference", "interventionRequired", "createdAt", "updatedAt"],
            all["items"]![0]!.AsObject().Select(property => property.Key));
    }

    [Theory]
    [InlineData("?status=preparing")]
    [InlineData("?status=Teleported")]
    [InlineData("?status=1")]
    [InlineData("?pageSize=0")]
    [InlineData("?pageSize=101")]
    [InlineData("?page=0")]
    [InlineData("?page=-1")]
    public async Task AnInvalidFilterOrPage_Answers400(string query)
    {
        fixture.RequireAvailable();
        var tenant = fixture.NewTenant(out var owner, out _, out _);

        using var response = await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments{query}", fixture.MerchantToken(owner));

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
    }

    [Theory]
    [InlineData("?page=abc")]
    [InlineData("?pageSize=1.5")]
    [InlineData("?orderId=not-a-guid")]
    public async Task AQueryValueOfTheWrongType_Answers400(string query)
    {
        fixture.RequireAvailable();
        var tenant = fixture.NewTenant(out var owner, out _, out _);

        using var response = await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments{query}", fixture.MerchantToken(owner));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TheHistory_IsOldestFirst_ShowsTheActorTypeOnly_AndPages()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        await Advance(tenant, id, owner, "preparation", "\"1\"");
        await Advance(tenant, id, owner, "packing", "\"2\"");

        var history = await ReadAsync(await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{id}/history", fixture.MerchantToken(owner)));
        var second = await ReadAsync(await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{id}/history?pageSize=1&page=2", fixture.MerchantToken(owner)));

        var items = history["items"]!.AsArray();
        Assert.Equal(["Create", "StartPreparation", "MarkPacked"], items.Select(item => item!["action"]!.GetValue<string>()));
        Assert.Equal(["System", "Merchant", "Merchant"], items.Select(item => item!["actorType"]!.GetValue<string>()));
        Assert.Equal((3L, 1, "StartPreparation"), (history["totalCount"]!.GetValue<long>(), second["items"]!.AsArray().Count, second["items"]![0]!["action"]!.GetValue<string>()));
        Assert.DoesNotContain(owner, history.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("actorSubject", history.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    // ---- the customer's view ----

    [Fact]
    public async Task ACustomer_SeesOnlyTheirOwnOrder_WithoutAnythingPrivate()
    {
        fixture.RequireAvailable();
        var (tenant, id, orderId, customer) = await CreateAsync();
        var owner = await Owner(tenant);
        await Advance(tenant, id, owner, "preparation", "\"1\"");
        await Advance(tenant, id, owner, "packing", "\"2\"");
        await PutShipment(tenant, id, owner, "\"3\"", note: "Fragile, merchant only");

        // Registered but not dispatched: the shipment is a merchant draft.
        using var draft = await SendAsync(HttpMethod.Get, $"/api/v1/fulfillment/orders/{orderId}", fixture.CustomerToken(customer));
        var beforeDispatch = await ReadAsync(draft);
        Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        Assert.Null(beforeDispatch["shipment"]);
        Assert.Equal("Packed", beforeDispatch["status"]!.GetValue<string>());
        Assert.Equal("\"4\"", draft.Headers.ETag?.ToString());
        Assert.Equal("no-store", draft.Headers.CacheControl?.ToString());

        await Advance(tenant, id, owner, "dispatch", "\"4\"");
        using var shipped = await SendAsync(HttpMethod.Get, $"/api/v1/fulfillment/orders/{orderId}", fixture.CustomerToken(customer));
        var view = await ReadAsync(shipped);

        Assert.Equal(["Pending", "Preparing", "Packed", "Shipped"], view["history"]!.AsArray().Select(item => item!["status"]!.GetValue<string>()));
        Assert.Equal(("Dispatched", "Example Post", "EX123456789"), (
            view["shipment"]!["status"]!.GetValue<string>(), view["shipment"]!["carrierName"]!.GetValue<string>(), view["shipment"]!["trackingReference"]!.GetValue<string>()));
        var text = view.ToJsonString();
        foreach (var forbidden in new[] { "merchant only", "productId", "variantId", "tenant", "actor", "intervention", "price", owner, "note", "customerSubject" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(["lineNumber", "sku", "name", "options", "quantity"], view["lines"]![0]!.AsObject().Select(property => property.Key));
    }

    [Fact]
    public async Task AnotherCustomer_AnUnknownOrder_AndAnOrderWithoutAFulfillmentYet_AreAllNotFound()
    {
        fixture.RequireAvailable();
        var (_, _, orderId, customer) = await CreateAsync();

        foreach (var (path, subject) in new[] { ($"/api/v1/fulfillment/orders/{orderId}", "another-customer"), ($"/api/v1/fulfillment/orders/{Guid.NewGuid()}", customer) })
        {
            using var response = await SendAsync(HttpMethod.Get, path, fixture.CustomerToken(subject));
            await AssertProblemAsync(response, HttpStatusCode.NotFound, "fulfillment-not-found");
        }
    }

    // ---- preconditions and states ----

    [Fact]
    public async Task AWriteWithoutIfMatch_Answers428_AndChangesNothing()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        var before = await StateAsync(id);

        foreach (var endpoint in new[] { "preparation", "packing", "shipment", "tracking", "dispatch", "delivery" })
        {
            using var response = await CallAsync(endpoint, tenant, id, fixture.MerchantToken(owner), ifMatch: null);
            await AssertProblemAsync(response, HttpStatusCode.PreconditionRequired, "precondition-required");
        }

        Assert.Equal(before, await StateAsync(id));
    }

    [Theory]
    [InlineData("W/\"1\"")]
    [InlineData("*")]
    [InlineData("1")]
    [InlineData("\"abc\"")]
    [InlineData("\"0\"")]
    [InlineData("\"-1\"")]
    [InlineData("\"99999999999999\"")]
    [InlineData("\"1\", \"2\"")]
    [InlineData("\"\"")]
    public async Task AMalformedWeakOrWildcardTag_Answers412_EvenOnARepeat(string tag)
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        await Advance(tenant, id, owner, "preparation", "\"1\"");
        var before = await StateAsync(id);

        using var change = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/packing", fixture.MerchantToken(owner), ifMatch: tag);
        using var repeat = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/preparation", fixture.MerchantToken(owner), ifMatch: tag);

        await AssertProblemAsync(change, HttpStatusCode.PreconditionFailed, "precondition-failed");
        await AssertProblemAsync(repeat, HttpStatusCode.PreconditionFailed, "precondition-failed");
        Assert.Equal(before, await StateAsync(id));
    }

    [Fact]
    public async Task AStaleTag_Answers412_ButARepeatWithAStaleStrongTag_Answers200_AndChangesNothing()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        var token = fixture.MerchantToken(owner);
        using var first = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/preparation", token, ifMatch: "\"1\"");
        Assert.Equal("\"2\"", first.Headers.ETag?.ToString());
        var after = await StateAsync(id);

        using var repeat = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/preparation", token, ifMatch: "\"1\"");
        using var stale = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/packing", token, ifMatch: "\"1\"");

        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        Assert.Equal("\"2\"", repeat.Headers.ETag?.ToString());
        Assert.Equal("Preparing", (await ReadAsync(repeat))["status"]!.GetValue<string>());
        await AssertProblemAsync(stale, HttpStatusCode.PreconditionFailed, "precondition-failed");
        Assert.Equal(after, await StateAsync(id));
    }

    [Fact]
    public async Task AnIllegalTransition_Answers409_WithItsStatusAndAction_AndPersistsNothing()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        var before = await StateAsync(id);

        using var packing = await CallAsync("packing", tenant, id, fixture.MerchantToken(owner), ifMatch: "\"1\"");
        using var dispatch = await CallAsync("dispatch", tenant, id, fixture.MerchantToken(owner), ifMatch: "\"1\"");
        using var delivery = await CallAsync("delivery", tenant, id, fixture.MerchantToken(owner), ifMatch: "\"1\"");
        using var shipment = await CallAsync("shipment", tenant, id, fixture.MerchantToken(owner), ifMatch: "\"1\"");

        var problem = await AssertProblemAsync(packing, HttpStatusCode.Conflict, "invalid-transition");
        Assert.Equal(("Pending", "MarkPacked"), (problem["currentStatus"]!.GetValue<string>(), problem["action"]!.GetValue<string>()));
        await AssertProblemAsync(dispatch, HttpStatusCode.Conflict, "invalid-transition");
        await AssertProblemAsync(delivery, HttpStatusCode.Conflict, "invalid-transition");
        await AssertProblemAsync(shipment, HttpStatusCode.Conflict, "invalid-transition");
        Assert.Equal(before, await StateAsync(id));
    }

    [Fact]
    public async Task DispatchAndTrackingWithoutAShipment_Answer409ShipmentRequired()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        await Advance(tenant, id, owner, "preparation", "\"1\"");
        await Advance(tenant, id, owner, "packing", "\"2\"");
        var before = await StateAsync(id);

        using var dispatch = await CallAsync("dispatch", tenant, id, fixture.MerchantToken(owner), ifMatch: "\"3\"");
        using var tracking = await CallAsync("tracking", tenant, id, fixture.MerchantToken(owner), ifMatch: "\"3\"");

        await AssertProblemAsync(dispatch, HttpStatusCode.Conflict, "shipment-required");
        await AssertProblemAsync(tracking, HttpStatusCode.Conflict, "shipment-required");
        Assert.Equal(before, await StateAsync(id));
    }

    // ---- validation ----

    public static TheoryData<string, string> InvalidShipments() => new()
    {
        { "{\"carrierName\":\"\"}", "carrierName" },
        { "{}", "carrierName" },
        { "{\"carrierName\":\" padded \"}", "carrierName" },
        { "{\"carrierName\":\"bad\\u0007name\"}", "carrierName" },
        { "{\"carrierName\":\"Example Post\",\"trackingReference\":\"has space\"}", "trackingReference" },
        { "{\"carrierName\":\"Example Post\",\"trackingReference\":\"\"}", "trackingReference" },
        { "{\"carrierName\":\"Example Post\",\"note\":\"tab\\there\"}", "note" },
    };

    [Theory]
    [MemberData(nameof(InvalidShipments))]
    public async Task AnInvalidShipment_Answers400_NamingTheMember_AndPersistsNothing(string json, string member)
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        await Advance(tenant, id, owner, "preparation", "\"1\"");
        await Advance(tenant, id, owner, "packing", "\"2\"");
        var before = await StateAsync(id);

        using var response = await SendRawAsync(HttpMethod.Put, $"{Base}{tenant}/fulfillments/{id}/shipment", fixture.MerchantToken(owner), json, "\"3\"");

        var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
        Assert.NotNull(problem["errors"]![member]);
        Assert.Equal(before, await StateAsync(id));
    }

    [Fact]
    public async Task OversizedFields_AreRefused()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        await Advance(tenant, id, owner, "preparation", "\"1\"");
        await Advance(tenant, id, owner, "packing", "\"2\"");
        var path = $"{Base}{tenant}/fulfillments/{id}/shipment";
        var token = fixture.MerchantToken(owner);

        using var longCarrier = await SendRawAsync(HttpMethod.Put, path, token, JsonSerializer.Serialize(new { carrierName = new string('c', 101) }), "\"3\"");
        using var longTracking = await SendRawAsync(HttpMethod.Put, path, token, JsonSerializer.Serialize(new { carrierName = "Post", trackingReference = new string('1', 65) }), "\"3\"");
        using var longNote = await SendRawAsync(HttpMethod.Put, path, token, JsonSerializer.Serialize(new { carrierName = "Post", note = new string('n', 501) }), "\"3\"");

        await AssertProblemAsync(longCarrier, HttpStatusCode.BadRequest, "validation-failed");
        await AssertProblemAsync(longTracking, HttpStatusCode.BadRequest, "validation-failed");
        await AssertProblemAsync(longNote, HttpStatusCode.BadRequest, "validation-failed");
        Assert.Equal(3L, await Version(id));
    }

    [Theory]
    [InlineData("shipment", "{\"carrierName\":\"Post\",\"provider\":\"Manual\"}")]
    [InlineData("shipment", "{\"carrierName\":\"Post\",\"status\":\"Dispatched\"}")]
    [InlineData("shipment", "{\"carrierName\":\"Post\"")]
    [InlineData("shipment", "not json")]
    [InlineData("shipment", "{\"carrierName\":42}")]
    [InlineData("shipment", "[1]")]
    [InlineData("tracking", "{\"trackingReference\":\"EX1\",\"carrierName\":\"Other\"}")]
    [InlineData("tracking", "{\"trackingReference\":[\"EX1\"]}")]
    public async Task ABodyWithAnUnknownMemberOrOfTheWrongShape_Answers400(string endpoint, string json)
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        await Advance(tenant, id, owner, "preparation", "\"1\"");
        await Advance(tenant, id, owner, "packing", "\"2\"");
        var path = endpoint == "shipment" ? $"{Base}{tenant}/fulfillments/{id}/shipment" : $"{Base}{tenant}/fulfillments/{id}/shipment/tracking";

        using var response = await SendRawAsync(HttpMethod.Put, path, fixture.MerchantToken(owner), json, "\"3\"");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(3L, await Version(id));
    }

    // ---- membership verification ----

    [Theory]
    [InlineData("status-500")]
    [InlineData("status-401")]
    [InlineData("malformed-verdict")]
    [InlineData("active-without-role")]
    [InlineData("role-lowercase")]
    [InlineData("role-too-long")]
    [InlineData("role-with-symbol")]
    public async Task WithoutAVerdict_EveryMerchantRequestAnswers503_AndNothingIsReadOrWritten(string failure)
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        var before = await StateAsync(id);
        try
        {
            switch (failure)
            {
                case "status-500": fixture.Order.MembershipFailure = HttpStatusCode.InternalServerError; break;
                case "status-401": fixture.Order.MembershipFailure = HttpStatusCode.Unauthorized; break;
                case "malformed-verdict": fixture.Order.MembershipRawAnswer = "{\"unexpected\":true}"; break;
                case "active-without-role": fixture.Order.MembershipRawAnswer = "{\"active\":true,\"role\":null}"; break;
                case "role-lowercase": fixture.Order.MembershipRawAnswer = "{\"active\":true,\"role\":\"merchantOwner\"}"; break;
                case "role-too-long": fixture.Order.MembershipRawAnswer = $"{{\"active\":true,\"role\":\"M{new string('a', 40)}\"}}"; break;
                default: fixture.Order.MembershipRawAnswer = "{\"active\":true,\"role\":\"Merchant-Owner\"}"; break;
            }

            foreach (var endpoint in Endpoints)
            {
                using var response = await CallAsync(endpoint, tenant, id, fixture.MerchantToken(owner));
                var problem = await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "membership-unavailable");
                Assert.Equal("5", response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Assert.NotNull(problem["correlationId"]);
            }
        }
        finally
        {
            fixture.Order.HealMembership();
        }

        Assert.Equal(before, await StateAsync(id));
        Assert.DoesNotContain(fixture.Logs.AllText(), text => text.Contains(owner, StringComparison.Ordinal) && text.Contains("verdict", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WhenIdentityRefusesTheServiceClient_MerchantRequestsAnswer503()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);

        // A new host has no cached service token.
        await using var factory = fixture.CreateFactory();
        using var client = factory.CreateClient();
        fixture.Order.RefuseTokens = HttpStatusCode.BadRequest;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{id}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.MerchantToken(owner));
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

            await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "membership-unavailable");
        }
        finally
        {
            fixture.Order.RefuseTokens = null;
        }
    }

    [Fact]
    public async Task AVerdict_IsNeverCached_AndTheVerifierAsksWithItsOwnScopeAndTheCorrelationId()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);
        var token = fixture.MerchantToken(owner);
        var calls = fixture.Order.MembershipCalls;

        using var first = await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{id}", token, correlationId: "corr-verdict-1");
        fixture.Order.RemoveMember(tenant, owner);
        using var second = await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{id}", token, correlationId: "corr-verdict-2");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await AssertProblemAsync(second, HttpStatusCode.NotFound, "tenant-not-found");
        Assert.Equal(calls + 2, fixture.Order.MembershipCalls);
        Assert.Equal("corr-verdict-2", fixture.Order.LastMembershipCorrelationId);
        Assert.Contains(StubOrder.MembershipScope, fixture.Order.TokenScopes);
    }

    // ---- the whole lifecycle ----

    [Fact]
    public async Task TheMerchantLifecycle_ThroughHttp_ProducesTheDocumentedHistoryEventsAndRepresentations()
    {
        fixture.RequireAvailable();
        var (tenant, id, orderId, customer) = await CreateAsync();
        var owner = await Owner(tenant);
        var staff = $"staff-{Guid.NewGuid():N}";
        fixture.Order.SetMember(tenant, staff, "MerchantStaff");
        var etag = "\"1\"";

        // Staff works the fulfillment up to the dispatch; the stale-tag repeat rule is exercised on the way.
        etag = await StepAsync(tenant, id, staff, "preparation", etag, "Preparing");
        etag = await StepAsync(tenant, id, staff, "packing", etag, "Packed");

        using var registered = await SendRawAsync(HttpMethod.Put, $"{Base}{tenant}/fulfillments/{id}/shipment", fixture.MerchantToken(staff),
            "{\"carrierName\":\"Example Post\",\"trackingReference\":\"EX1\",\"note\":\"Fragile\"}", etag);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        etag = registered.Headers.ETag!.ToString();
        var shipment = (await ReadAsync(registered))["shipment"]!;
        Assert.Equal(("Manual", "Registered", "Example Post", "EX1", "Fragile"), (
            shipment["providerKind"]!.GetValue<string>(), shipment["status"]!.GetValue<string>(), shipment["carrierName"]!.GetValue<string>(),
            shipment["trackingReference"]!.GetValue<string>(), shipment["note"]!.GetValue<string>()));

        // The same content again is a repeat: no new version.
        using var same = await SendRawAsync(HttpMethod.Put, $"{Base}{tenant}/fulfillments/{id}/shipment", fixture.MerchantToken(staff),
            "{\"carrierName\":\"Example Post\",\"trackingReference\":\"EX1\",\"note\":\"Fragile\"}", etag);
        Assert.Equal(etag, same.Headers.ETag!.ToString());

        // A full replacement clears an absent optional member.
        using var replaced = await SendRawAsync(HttpMethod.Put, $"{Base}{tenant}/fulfillments/{id}/shipment", fixture.MerchantToken(staff),
            "{\"carrierName\":\"Example Post\"}", etag);
        etag = replaced.Headers.ETag!.ToString();
        Assert.Null((await ReadAsync(replaced))["shipment"]!["trackingReference"]);

        using var tracked = await SendRawAsync(HttpMethod.Put, $"{Base}{tenant}/fulfillments/{id}/shipment/tracking", fixture.MerchantToken(staff), "{\"trackingReference\":\"EX123456789\"}", etag);
        Assert.Equal(HttpStatusCode.OK, tracked.StatusCode);
        etag = tracked.Headers.ETag!.ToString();

        etag = await StepAsync(tenant, id, staff, "dispatch", etag, "Shipped");

        // A dispatched shipment is not replaced, but its tracking reference may be corrected.
        using var late = await SendRawAsync(HttpMethod.Put, $"{Base}{tenant}/fulfillments/{id}/shipment", fixture.MerchantToken(staff), "{\"carrierName\":\"Other\"}", etag);
        await AssertProblemAsync(late, HttpStatusCode.Conflict, "invalid-transition");
        using var corrected = await SendRawAsync(HttpMethod.Put, $"{Base}{tenant}/fulfillments/{id}/shipment/tracking", fixture.MerchantToken(staff), "{\"trackingReference\":\"EX999\"}", etag);
        Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        etag = corrected.Headers.ETag!.ToString();

        // Staff may not confirm the delivery; the owner may.
        using var denied = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/delivery", fixture.MerchantToken(staff), ifMatch: etag);
        await AssertProblemAsync(denied, HttpStatusCode.Forbidden, "permission-denied");
        etag = await StepAsync(tenant, id, owner, "delivery", etag, "Delivered");

        var history = await ReadAsync(await SendAsync(HttpMethod.Get, $"{Base}{tenant}/fulfillments/{id}/history?pageSize=100", fixture.MerchantToken(owner)));
        Assert.Equal(
            ["Create", "StartPreparation", "MarkPacked", "RegisterShipment", "RegisterShipment", "UpdateTracking", "Dispatch", "UpdateTracking", "ConfirmDelivery"],
            history["items"]!.AsArray().Select(item => item!["action"]!.GetValue<string>()));

        // Exactly the documented events, once each: creation, dispatch and delivery (ADR-039).
        var events = await fixture.Database.RowsAsync("SELECT EventType FROM OutboxMessages WHERE Envelope LIKE '%' + CONVERT(varchar(36), @id) + '%' ORDER BY Sequence", ("@id", id));
        Assert.Equal(["FulfillmentCreated", "ShipmentDispatched", "FulfillmentDelivered"], events.Select(row => (string)row["EventType"]!));
        var dispatched = JsonNode.Parse((string)(await fixture.Database.RowsAsync("SELECT Envelope FROM OutboxMessages WHERE EventType = 'ShipmentDispatched' AND Envelope LIKE '%' + CONVERT(varchar(36), @id) + '%'", ("@id", id))).Single()["Envelope"]!)!;
        Assert.Equal("EX123456789", dispatched["payload"]!["trackingReference"]!.GetValue<string>());

        // The customer follows along, and the final view has the delivery.
        using var view = await SendAsync(HttpMethod.Get, $"/api/v1/fulfillment/orders/{orderId}", fixture.CustomerToken(customer));
        var final = await ReadAsync(view);
        Assert.Equal(("Delivered", "Delivered"), (final["status"]!.GetValue<string>(), final["shipment"]!["status"]!.GetValue<string>()));
        Assert.NotNull(final["shipment"]!["deliveredAt"]);
    }

    [Fact]
    public async Task ProblemsCarryTheContractsMembers_NoStore_AndTheCorrelationId_AndLeakNoDetail()
    {
        fixture.RequireAvailable();
        var (tenant, id, _, _) = await CreateAsync();
        var owner = await Owner(tenant);

        using var response = await CallAsync("packing", tenant, id, fixture.MerchantToken(owner), ifMatch: "\"1\"", correlationId: "corr-problem-1");

        var problem = await AssertProblemAsync(response, HttpStatusCode.Conflict, "invalid-transition");
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("corr-problem-1", response.Headers.GetValues("X-Correlation-ID").Single());
        Assert.Equal(("corr-problem-1", $"POST {Base}{tenant}/fulfillments/{id}/packing"), (problem["correlationId"]!.GetValue<string>(), problem["instance"]!.GetValue<string>()));
        Assert.NotNull(problem["traceId"]);
        Assert.NotNull(problem["title"]);
        Assert.DoesNotContain("Exception", problem.ToJsonString(), StringComparison.Ordinal);
    }

    // ---- helpers ----

    /// <summary>A fulfillment the production way: the confirmed event, Order's snapshot, one worker cycle.</summary>
    private async Task<(Guid Tenant, Guid Id, Guid OrderId, string Customer)> CreateAsync(Guid? tenant = null, int lines = 2)
    {
        var tenantId = tenant ?? fixture.NewTenant(out _, out _, out _);
        if (tenant is null)
        {
            // NewTenant registered its members already.
        }

        var orderId = Guid.CreateVersion7();
        var customer = $"customer-{Guid.NewGuid():N}";
        fixture.Order.Confirmed(orderId, StubOrder.SnapshotBody(orderId, tenantId, customer, lines: lines));
        var (_, effect) = await TestEvents.ApplyAsync(fixture.Factory, TestEvents.Confirmed(orderId, tenantId));
        Assert.Equal("intake_created", effect);
        await Eventually.TrueAsync(
            async () =>
            {
                await fixture.RunIntakesAsync();
                return await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM Fulfillments WHERE OrderId = @o", ("@o", orderId)) == 1;
            },
            TimeSpan.FromSeconds(30),
            "the fulfillment was created");
        var id = await fixture.Database.ScalarAsync<Guid>("SELECT Id FROM Fulfillments WHERE OrderId = @o", ("@o", orderId));
        return (tenantId, id, orderId, customer);
    }

    private async Task<string> Owner(Guid tenant)
    {
        var owner = $"owner-{Guid.NewGuid():N}";
        fixture.Order.SetMember(tenant, owner, "MerchantOwner");
        return await Task.FromResult(owner);
    }

    private Task<HttpResponseMessage> CallAsync(string endpoint, Guid tenant, Guid id, string token, string? ifMatch = "\"1\"", string? correlationId = null)
    {
        var root = $"{Base}{tenant}/fulfillments";
        return endpoint switch
        {
            "list" => SendAsync(HttpMethod.Get, root, token, correlationId: correlationId),
            "detail" => SendAsync(HttpMethod.Get, $"{root}/{id}", token, correlationId: correlationId),
            "history" => SendAsync(HttpMethod.Get, $"{root}/{id}/history", token, correlationId: correlationId),
            "preparation" => SendAsync(HttpMethod.Post, $"{root}/{id}/preparation", token, ifMatch: ifMatch, correlationId: correlationId),
            "packing" => SendAsync(HttpMethod.Post, $"{root}/{id}/packing", token, ifMatch: ifMatch, correlationId: correlationId),
            "shipment" => SendRawAsync(HttpMethod.Put, $"{root}/{id}/shipment", token, "{\"carrierName\":\"Example Post\"}", ifMatch, correlationId),
            "tracking" => SendRawAsync(HttpMethod.Put, $"{root}/{id}/shipment/tracking", token, "{\"trackingReference\":\"EX1\"}", ifMatch, correlationId),
            "dispatch" => SendAsync(HttpMethod.Post, $"{root}/{id}/dispatch", token, ifMatch: ifMatch, correlationId: correlationId),
            "delivery" => SendAsync(HttpMethod.Post, $"{root}/{id}/delivery", token, ifMatch: ifMatch, correlationId: correlationId),
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
        };
    }

    /// <summary>Runs one action, asserts 200 and the new status, and returns the new tag.</summary>
    private async Task<string> StepAsync(Guid tenant, Guid id, string subject, string action, string etag, string expectedStatus)
    {
        using var response = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/{action}", fixture.MerchantToken(subject), ifMatch: etag);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedStatus, (await ReadAsync(response))["status"]!.GetValue<string>());
        return response.Headers.ETag!.ToString();
    }

    private async Task Advance(Guid tenant, Guid id, string subject, string action, string etag)
    {
        using var response = await SendAsync(HttpMethod.Post, $"{Base}{tenant}/fulfillments/{id}/{action}", fixture.MerchantToken(subject), ifMatch: etag);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task PutShipment(Guid tenant, Guid id, string subject, string etag, string note = "Fragile")
    {
        using var response = await SendRawAsync(
            HttpMethod.Put, $"{Base}{tenant}/fulfillments/{id}/shipment", fixture.MerchantToken(subject),
            JsonSerializer.Serialize(new { carrierName = "Example Post", trackingReference = "EX123456789", note }), etag);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Version, history rows and outbox rows of a fulfillment: a failed request changes none of them.</summary>
    private async Task<(long Version, string Status, int History, int Outbox)> StateAsync(Guid id) => (
        await Version(id),
        await Status(id),
        await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM FulfillmentTransitions WHERE FulfillmentId = @id", ("@id", id)),
        await fixture.Database.ScalarAsync<int>("SELECT COUNT(*) FROM OutboxMessages WHERE Envelope LIKE '%' + CONVERT(varchar(36), @id) + '%'", ("@id", id)));

    private async Task<long> Version(Guid id) => await fixture.Database.ScalarAsync<int>("SELECT Version FROM Fulfillments WHERE Id = @id", ("@id", id));

    private async Task<string> Status(Guid id) => await fixture.Database.ScalarAsync<string>("SELECT Status FROM Fulfillments WHERE Id = @id", ("@id", id));

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, string? ifMatch = null, string? correlationId = null)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(method, path);
        Decorate(request, token, ifMatch, correlationId);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, string? token, string json, string? ifMatch = null, string? correlationId = null)
    {
        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(method, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        Decorate(request, token, ifMatch, correlationId);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static void Decorate(HttpRequestMessage request, string? token, string? ifMatch, string? correlationId)
    {
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (ifMatch is not null)
        {
            // The raw value: a malformed tag must reach the service as sent.
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (correlationId is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", correlationId);
        }
    }

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!.AsObject();

    private static async Task<JsonObject> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal(TypeBase + code, body["type"]!.GetValue<string>());
        return body;
    }
}

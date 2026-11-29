using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EnterpriseCommerce.Order.IntegrationTests.Infrastructure;

/// <summary>
/// The services Order calls, behind every HTTP client of the host, routed by host name: Identity's token endpoint, and
/// Cart's, Catalog's and Inventory's real contract shapes (CART_API_CONTRACT.md section 11, CATALOG_API_CONTRACT.md
/// section 2.2, INVENTORY_API_CONTRACT.md section 7). Those shapes are pinned against the real services by the consumer
/// contract tests in their own suites. Each stub can fail, stall or lose an answer on demand.
/// </summary>
public sealed class StubServices : HttpMessageHandler
{
    public static readonly Uri Identity = new("https://identity.test/");
    public static readonly Uri CartAddress = new("https://cart.test/");
    public static readonly Uri CatalogAddress = new("https://catalog.test/");
    public static readonly Uri InventoryAddress = new("https://inventory.test/");
    public static readonly Uri PaymentAddress = new("https://payment.test/");

    public StubCart Cart { get; } = new();

    public StubCatalog Catalog { get; } = new();

    public StubInventory Inventory { get; } = new();

    public StubPayment Payment { get; } = new();

    /// <summary>The correlation IDs every stub received, in order.</summary>
    public ConcurrentQueue<(string Host, string? CorrelationId, bool Authenticated)> Requests { get; } = new();

    public int TokenRequests => Volatile.Read(ref _tokenRequests);

    private int _tokenRequests;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var host = request.RequestUri!.Host;
        var correlation = request.Headers.TryGetValues("X-Correlation-ID", out var values) ? values.Single() : null;
        Requests.Enqueue((host, correlation, request.Headers.Authorization is { Scheme: "Bearer" }));
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        return host switch
        {
            "identity.test" => Token(),
            "cart.test" => await Cart.HandleAsync(request, body, cancellationToken),
            "catalog.test" => await Catalog.HandleAsync(request, cancellationToken),
            "inventory.test" => await Inventory.HandleAsync(request, body, cancellationToken),
            "payment.test" => await Payment.HandleAsync(request, body, cancellationToken),
            _ => new HttpResponseMessage(HttpStatusCode.BadGateway),
        };
    }

    private HttpResponseMessage Token()
    {
        Interlocked.Increment(ref _tokenRequests);
        return Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = "test-service-token", ["token_type"] = "Bearer", ["expires_in"] = 300 });
    }

    internal static HttpResponseMessage Json(HttpStatusCode status, JsonNode body, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, mediaType) };

    internal static HttpResponseMessage Problem(HttpStatusCode status, string type, params (string Name, JsonNode? Value)[] extensions)
    {
        var problem = new JsonObject { ["type"] = type, ["title"] = "stub", ["status"] = (int)status };
        foreach (var (name, value) in extensions)
        {
            problem[name] = value;
        }

        return Json(status, problem, "application/problem+json");
    }
}

/// <summary>One injected misbehaviour of a stub's next call.</summary>
public enum StubFault
{
    /// <summary>Answer this status, without applying anything.</summary>
    Status,

    /// <summary>Stall until the client gives up, without applying anything.</summary>
    TimeoutBeforeApply,

    /// <summary>Apply the call, then stall until the client gives up: the answer is lost.</summary>
    TimeoutAfterApply,
}

public sealed record StubFailure(StubFault Fault, HttpStatusCode Status = HttpStatusCode.ServiceUnavailable)
{
    public static readonly StubFailure LostAnswer = new(StubFault.TimeoutAfterApply);
    public static readonly StubFailure Timeout = new(StubFault.TimeoutBeforeApply);

    public static StubFailure Answer(HttpStatusCode status) => new(StubFault.Status, status);
}

/// <summary>Cart's checkout hand-off (CART_API_CONTRACT.md section 11).</summary>
public sealed class StubCart
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/cart/";
    private readonly ConcurrentDictionary<string, CartState> _carts = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<StubFailure> _snapshotFailures = new();
    private readonly ConcurrentQueue<StubFailure> _completionFailures = new();
    private readonly Lock _lock = new();
    private int _completions;

    public int Completions => Volatile.Read(ref _completions);

    public void FailNextSnapshot(StubFailure failure) => _snapshotFailures.Enqueue(failure);

    public void FailNextCompletion(StubFailure failure) => _completionFailures.Enqueue(failure);

    /// <summary>Puts a cart with the lines; returns its ID and version.</summary>
    public (Guid CartId, int Version) Put(string customer, Guid merchant, string currency, params StubCartLine[] lines)
    {
        lock (_lock)
        {
            var version = _carts.TryGetValue(customer, out var existing) ? existing.Version + 1 : 1;
            var cart = new CartState(existing?.Id ?? Guid.CreateVersion7(), version, merchant, currency, [.. lines]);
            _carts[customer] = cart;
            return (cart.Id, cart.Version);
        }
    }

    public int ItemCount(string customer) => _carts.TryGetValue(customer, out var cart) ? cart.Lines.Count : 0;

    public int VersionOf(string customer) => _carts.TryGetValue(customer, out var cart) ? cart.Version : 0;

    internal async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, string? body, CancellationToken cancellationToken)
    {
        using var json = JsonDocument.Parse(body ?? "{}");
        var subject = json.RootElement.GetProperty("customerSubject").GetString()!;
        var version = json.RootElement.GetProperty("cartVersion").GetInt32();
        if (request.RequestUri!.AbsolutePath == "/internal/v1/cart/checkout-snapshots")
        {
            if (await Faulted(_snapshotFailures, cancellationToken) is { } fault)
            {
                return fault;
            }

            lock (_lock)
            {
                if (!_carts.TryGetValue(subject, out var cart) || cart.Lines.Count == 0)
                {
                    return StubServices.Problem(HttpStatusCode.UnprocessableEntity, TypeBase + "cart-empty");
                }

                return cart.Version != version
                    ? StubServices.Problem(HttpStatusCode.Conflict, TypeBase + "cart-version-mismatch", ("currentVersion", cart.Version))
                    : StubServices.Json(HttpStatusCode.OK, cart.ToJson());
            }
        }

        Interlocked.Increment(ref _completions);
        var cartId = json.RootElement.GetProperty("cartId").GetGuid();
        if (_completionFailures.TryDequeue(out var failure))
        {
            if (failure.Fault == StubFault.TimeoutAfterApply)
            {
                Complete(subject, cartId, version);
            }

            return await Fail(failure, cancellationToken);
        }

        return StubServices.Json(HttpStatusCode.OK, new JsonObject { ["outcome"] = Complete(subject, cartId, version) });
    }

    private string Complete(string subject, Guid cartId, int version)
    {
        lock (_lock)
        {
            if (!_carts.TryGetValue(subject, out var cart))
            {
                return "noCart";
            }

            if (cart.Id != cartId || cart.Version != version)
            {
                return "cartChanged";
            }

            _carts[subject] = cart with { Version = cart.Version + 1, Lines = [] };
            return "cleared";
        }
    }

    internal static async Task<HttpResponseMessage?> Faulted(ConcurrentQueue<StubFailure> failures, CancellationToken cancellationToken) =>
        failures.TryDequeue(out var failure) ? await Fail(failure, cancellationToken) : null;

    internal static async Task<HttpResponseMessage> Fail(StubFailure failure, CancellationToken cancellationToken)
    {
        if (failure.Fault == StubFault.Status)
        {
            return new HttpResponseMessage(failure.Status);
        }

        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Unreachable.");
    }

    private sealed record CartState(Guid Id, int Version, Guid Merchant, string Currency, List<StubCartLine> Lines)
    {
        public JsonObject ToJson() => new()
        {
            ["id"] = Id,
            ["version"] = Version,
            ["merchantTenantId"] = Merchant,
            ["currency"] = Currency,
            ["items"] = new JsonArray([.. Lines.Select(line => (JsonNode)new JsonObject
            {
                ["id"] = line.ItemId,
                ["productId"] = line.ProductId,
                ["variantId"] = line.VariantId,
                ["name"] = "Blue shirt",
                ["sku"] = "BS-M",
                ["options"] = new JsonArray(),
                ["image"] = null,
                ["quantity"] = line.Quantity,
                ["unitPrice"] = new JsonObject { ["amount"] = line.UnitPrice, ["currency"] = line.Currency ?? Currency },
                ["lineTotal"] = new JsonObject { ["amount"] = line.UnitPrice * line.Quantity, ["currency"] = line.Currency ?? Currency },
                ["availability"] = line.Availability,
            })]),
        };
    }
}

/// <summary>A cart line as Cart shows it: the price is the one the customer saw.</summary>
public sealed record StubCartLine(Guid ProductId, Guid VariantId, int Quantity, decimal UnitPrice, string Availability = "available", string? Currency = null)
{
    public Guid ItemId { get; } = Guid.CreateVersion7();
}

/// <summary>Catalog's public product read (CATALOG_API_CONTRACT.md section 2.2).</summary>
public sealed class StubCatalog
{
    private const string NotFoundType = "https://errors.enterprisecommerce.example/catalog/product-not-found";
    private readonly ConcurrentDictionary<Guid, JsonObject> _products = new();
    private readonly ConcurrentQueue<StubFailure> _failures = new();

    /// <summary>When set, every read answers this raw body with 200.</summary>
    public string? RawAnswer { get; set; }

    public void FailNext(StubFailure failure) => _failures.Enqueue(failure);

    /// <summary>Publishes a product with active variants at the prices; returns the product ID.</summary>
    public Guid Publish(Guid tenantId, params (Guid VariantId, decimal Price)[] variants) => Publish(tenantId, "EUR", variants);

    public Guid Publish(Guid tenantId, string currency, params (Guid VariantId, decimal Price)[] variants)
    {
        var productId = Guid.CreateVersion7();
        _products[productId] = new JsonObject
        {
            ["id"] = productId,
            ["tenantId"] = tenantId,
            ["slug"] = $"p-{productId:N}",
            ["name"] = "Blue shirt",
            ["variants"] = new JsonArray([.. variants.Select(variant => (JsonNode)new JsonObject
            {
                ["id"] = variant.VariantId,
                ["sku"] = $"SKU-{variant.VariantId:N}"[..12],
                ["options"] = new JsonArray(new JsonObject { ["key"] = "size", ["value"] = "M" }),
                ["price"] = new JsonObject { ["amount"] = variant.Price, ["currency"] = currency },
                ["isActive"] = true,
            })]),
            ["media"] = new JsonArray(new JsonObject { ["id"] = Guid.CreateVersion7(), ["url"] = "https://cdn.example.com/a.jpg", ["altText"] = "Front", ["contentType"] = "image/jpeg" }),
        };
        return productId;
    }

    public void SetPrice(Guid productId, Guid variantId, decimal price, string? currency = null)
    {
        var variant = Variant(productId, variantId);
        variant["price"]!["amount"] = price;
        if (currency is not null)
        {
            variant["price"]!["currency"] = currency;
        }
    }

    public void Deactivate(Guid productId, Guid variantId) => Variant(productId, variantId)["isActive"] = false;

    public void Unpublish(Guid productId) => _products.TryRemove(productId, out _);

    internal async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (await StubCart.Faulted(_failures, cancellationToken) is { } fault)
        {
            return fault;
        }

        if (RawAnswer is { } raw)
        {
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(raw, Encoding.UTF8, "application/json") };
        }

        var productId = Guid.Parse(request.RequestUri!.Segments[^1]);
        return _products.TryGetValue(productId, out var product)
            ? StubServices.Json(HttpStatusCode.OK, product.DeepClone())
            : StubServices.Problem(HttpStatusCode.NotFound, NotFoundType);
    }

    private JsonObject Variant(Guid productId, Guid variantId) =>
        _products[productId]["variants"]!.AsArray().Select(node => node!.AsObject()).Single(variant => variant["id"]!.GetValue<Guid>() == variantId);
}

/// <summary>
/// Inventory's internal reservations (INVENTORY_API_CONTRACT.md section 7): all-or-nothing, idempotent per (tenant,
/// key) with the identical request answered in its current state, release as an idempotent transition, and expiry.
/// </summary>
public sealed class StubInventory
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/inventory/";
    private readonly Lock _lock = new();
    private readonly Dictionary<(Guid Tenant, Guid Variant), int> _available = [];
    private readonly Dictionary<(Guid Tenant, string Key), Reservation> _byKey = [];
    private readonly Dictionary<Guid, Reservation> _byId = [];
    private readonly ConcurrentQueue<StubFailure> _createFailures = new();
    private readonly ConcurrentQueue<StubFailure> _releaseFailures = new();
    private readonly ConcurrentQueue<StubFailure> _commitFailures = new();
    private int _creates;
    private int _releases;
    private int _commits;

    public int Commits => Volatile.Read(ref _commits);

    public void FailNextCommit(StubFailure failure) => _commitFailures.Enqueue(failure);

    public int Creates => Volatile.Read(ref _creates);

    public int Releases => Volatile.Read(ref _releases);

    public void Stock(Guid tenantId, Guid variantId, int available)
    {
        lock (_lock)
        {
            _available[(tenantId, variantId)] = available;
        }
    }

    public int Available(Guid tenantId, Guid variantId)
    {
        lock (_lock)
        {
            return _available.GetValueOrDefault((tenantId, variantId));
        }
    }

    public void FailNextCreate(StubFailure failure) => _createFailures.Enqueue(failure);

    public void FailNextRelease(StubFailure failure) => _releaseFailures.Enqueue(failure);

    /// <summary>The reservations created for a key: Order must never create two for one order.</summary>
    public int CountFor(Guid tenantId, string key)
    {
        lock (_lock)
        {
            return _byKey.ContainsKey((tenantId, key)) ? 1 : 0;
        }
    }

    public (Guid Id, string Status, DateTimeOffset ExpiresAt)? Find(Guid tenantId, string key)
    {
        lock (_lock)
        {
            return _byKey.TryGetValue((tenantId, key), out var reservation) ? (reservation.Id, reservation.Status, reservation.ExpiresAt) : null;
        }
    }

    /// <summary>Expires an active reservation, as Inventory's worker does; returns whether it changed.</summary>
    public bool Expire(Guid reservationId)
    {
        lock (_lock)
        {
            if (!_byId.TryGetValue(reservationId, out var reservation) || reservation.Status != "Active")
            {
                return false;
            }

            End(reservation, "Expired");
            return true;
        }
    }

    internal async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, string? body, CancellationToken cancellationToken)
    {
        var segments = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
        var tenantId = Guid.Parse(segments[4]);
        if (segments.Length == 6)
        {
            Interlocked.Increment(ref _creates);
            var key = request.Headers.GetValues("Idempotency-Key").Single();
            if (_createFailures.TryDequeue(out var failure))
            {
                if (failure.Fault == StubFault.TimeoutAfterApply)
                {
                    Create(tenantId, key, body!);
                }

                return await StubCart.Fail(failure, cancellationToken);
            }

            return Create(tenantId, key, body!);
        }

        var reservationId = Guid.Parse(segments[6]);
        if (segments[7] == "commit")
        {
            Interlocked.Increment(ref _commits);
            if (_commitFailures.TryDequeue(out var commitFailure))
            {
                if (commitFailure.Fault == StubFault.TimeoutAfterApply)
                {
                    Commit(tenantId, reservationId);
                }

                return await StubCart.Fail(commitFailure, cancellationToken);
            }

            return Commit(tenantId, reservationId);
        }

        Interlocked.Increment(ref _releases);
        if (_releaseFailures.TryDequeue(out var releaseFailure))
        {
            if (releaseFailure.Fault == StubFault.TimeoutAfterApply)
            {
                Release(tenantId, reservationId);
            }

            return await StubCart.Fail(releaseFailure, cancellationToken);
        }

        return Release(tenantId, reservationId);
    }

    private HttpResponseMessage Create(Guid tenantId, string key, string body)
    {
        using var json = JsonDocument.Parse(body);
        var lines = json.RootElement.GetProperty("lines").EnumerateArray()
            .Select(line => (Variant: line.GetProperty("variantId").GetGuid(), Quantity: line.GetProperty("quantity").GetInt32()))
            .OrderBy(line => line.Variant)
            .ToList();
        var reference = json.RootElement.GetProperty("reference").GetString();
        var lifetime = json.RootElement.GetProperty("expiresInSeconds").GetInt32();
        var fingerprint = $"{string.Join(",", lines)}|{reference}|{lifetime}";

        lock (_lock)
        {
            if (_byKey.TryGetValue((tenantId, key), out var existing))
            {
                return existing.Fingerprint == fingerprint
                    ? StubServices.Json(HttpStatusCode.OK, existing.ToJson(tenantId))
                    : StubServices.Problem(HttpStatusCode.UnprocessableEntity, TypeBase + "idempotency-key-reused");
            }

            var unknown = lines.Where(line => !_available.ContainsKey((tenantId, line.Variant))).Select(line => (JsonNode)JsonValue.Create(line.Variant)!).ToArray();
            if (unknown.Length > 0)
            {
                return StubServices.Problem(HttpStatusCode.UnprocessableEntity, TypeBase + "inventory-item-not-found", ("variantIds", new JsonArray(unknown)));
            }

            var scarce = lines.Where(line => _available[(tenantId, line.Variant)] < line.Quantity).Select(line => (JsonNode)JsonValue.Create(line.Variant)!).ToArray();
            if (scarce.Length > 0)
            {
                return StubServices.Problem(HttpStatusCode.Conflict, TypeBase + "insufficient-stock", ("variantIds", new JsonArray(scarce)));
            }

            foreach (var (variant, quantity) in lines)
            {
                _available[(tenantId, variant)] -= quantity;
            }

            var reservation = new Reservation(Guid.CreateVersion7(), tenantId, fingerprint, lines, reference, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(lifetime));
            _byKey[(tenantId, key)] = reservation;
            _byId[reservation.Id] = reservation;
            return StubServices.Json(HttpStatusCode.Created, reservation.ToJson(tenantId));
        }
    }

    private HttpResponseMessage Release(Guid tenantId, Guid reservationId)
    {
        lock (_lock)
        {
            if (!_byId.TryGetValue(reservationId, out var reservation) || reservation.Tenant != tenantId)
            {
                return StubServices.Problem(HttpStatusCode.NotFound, TypeBase + "reservation-not-found");
            }

            if (reservation.Status == "Committed")
            {
                return StubServices.Problem(HttpStatusCode.Conflict, TypeBase + "reservation-committed");
            }

            if (reservation.Status == "Active")
            {
                End(reservation, reservation.ExpiresAt <= DateTimeOffset.UtcNow ? "Expired" : "Released");
            }

            return StubServices.Json(HttpStatusCode.OK, reservation.ToJson(tenantId));
        }
    }

    /// <summary>INVENTORY_API_CONTRACT.md section 7.3: the units leave stock; a repeat is unchanged; an ended reservation is refused.</summary>
    private HttpResponseMessage Commit(Guid tenantId, Guid reservationId)
    {
        lock (_lock)
        {
            if (!_byId.TryGetValue(reservationId, out var reservation) || reservation.Tenant != tenantId)
            {
                return StubServices.Problem(HttpStatusCode.NotFound, TypeBase + "reservation-not-found");
            }

            if (reservation.Status == "Active" && reservation.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                End(reservation, "Expired");
            }

            switch (reservation.Status)
            {
                case "Active":
                    reservation.Status = "Committed";
                    reservation.Version = 2;
                    return StubServices.Json(HttpStatusCode.OK, reservation.ToJson(tenantId));
                case "Committed":
                    return StubServices.Json(HttpStatusCode.OK, reservation.ToJson(tenantId));
                case "Released":
                    return StubServices.Problem(HttpStatusCode.Conflict, TypeBase + "reservation-released");
                default:
                    return StubServices.Problem(HttpStatusCode.Conflict, TypeBase + "reservation-expired");
            }
        }
    }

    /// <summary>The status of a reservation, or <c>null</c>.</summary>
    public string? StatusOf(Guid reservationId)
    {
        lock (_lock)
        {
            return _byId.TryGetValue(reservationId, out var reservation) ? reservation.Status : null;
        }
    }

    private void End(Reservation reservation, string status)
    {
        foreach (var (variant, quantity) in reservation.Lines)
        {
            _available[(reservation.Tenant, variant)] += quantity;
        }

        reservation.Status = status;
        reservation.Version = 2;
    }

    private sealed class Reservation(Guid id, Guid tenant, string fingerprint, List<(Guid Variant, int Quantity)> lines, string? reference, DateTimeOffset createdAt, DateTimeOffset expiresAt)
    {
        public Guid Id { get; } = id;

        public Guid Tenant { get; } = tenant;

        public string Fingerprint { get; } = fingerprint;

        public List<(Guid Variant, int Quantity)> Lines { get; } = lines;

        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public string Status { get; set; } = "Active";

        public long Version { get; set; } = 1;

        public JsonObject ToJson(Guid tenantId) => new()
        {
            ["id"] = Id,
            ["tenantId"] = tenantId,
            ["status"] = Status,
            ["lines"] = new JsonArray([.. Lines.Select(line => (JsonNode)new JsonObject
            {
                ["inventoryItemId"] = Guid.CreateVersion7(),
                ["productId"] = Guid.CreateVersion7(),
                ["variantId"] = line.Variant,
                ["quantity"] = line.Quantity,
            })]),
            ["reference"] = reference,
            ["createdAt"] = createdAt,
            ["expiresAt"] = ExpiresAt,
            ["completedAt"] = Status == "Active" ? null : DateTimeOffset.UtcNow,
            ["version"] = Version,
        };
    }
}

/// <summary>
/// Payment's internal payment creation (PAYMENT_API_CONTRACT.md section 3), pinned against the real Payment service by
/// its own suite and by the end-to-end tests: idempotent per key and body, one payment per order, and definitive refusals
/// on demand. It never charges anything: results reach Order as events, which the tests publish or apply.
/// </summary>
public sealed class StubPayment
{
    private const string TypeBase = "https://errors.enterprisecommerce.example/payment/";
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string Body, Guid PaymentId, Guid OrderId)> _byKey = [];
    private readonly Dictionary<Guid, Guid> _byOrder = [];
    private readonly ConcurrentQueue<StubFailure> _failures = new();
    private readonly ConcurrentQueue<string> _refusals = new();
    private int _creates;

    public int Creates => Volatile.Read(ref _creates);

    /// <summary>Every create body received, in order.</summary>
    public ConcurrentQueue<JsonDocument> Bodies { get; } = new();

    public void FailNextCreate(StubFailure failure) => _failures.Enqueue(failure);

    /// <summary>Refuses the next create with a <c>409</c> of this code (<c>payment-window-elapsed</c>, <c>order-closed</c>).</summary>
    public void RefuseNextCreate(string code) => _refusals.Enqueue(code);

    public Guid? PaymentOf(Guid orderId)
    {
        lock (_lock)
        {
            return _byOrder.TryGetValue(orderId, out var id) ? id : null;
        }
    }

    internal async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, string? body, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _creates);
        Bodies.Enqueue(JsonDocument.Parse(body!));
        var key = request.Headers.GetValues("Idempotency-Key").Single();
        if (_refusals.TryDequeue(out var code))
        {
            return StubServices.Problem(HttpStatusCode.Conflict, TypeBase + code);
        }

        if (_failures.TryDequeue(out var failure))
        {
            if (failure.Fault == StubFault.TimeoutAfterApply)
            {
                Create(key, body!);
            }

            return await StubCart.Fail(failure, cancellationToken);
        }

        return Create(key, body!);
    }

    private HttpResponseMessage Create(string key, string body)
    {
        using var json = JsonDocument.Parse(body);
        var orderId = json.RootElement.GetProperty("orderId").GetGuid();
        lock (_lock)
        {
            if (_byKey.TryGetValue(key, out var existing))
            {
                return existing.Body == body
                    ? StubServices.Json(HttpStatusCode.OK, Answer(existing.PaymentId, orderId))
                    : StubServices.Problem(HttpStatusCode.UnprocessableEntity, TypeBase + "idempotency-key-reused");
            }

            if (_byOrder.TryGetValue(orderId, out var other))
            {
                return StubServices.Problem(HttpStatusCode.Conflict, TypeBase + "payment-exists", ("paymentId", JsonValue.Create(other)));
            }

            var paymentId = Guid.CreateVersion7();
            _byKey[key] = (body, paymentId, orderId);
            _byOrder[orderId] = paymentId;
            return StubServices.Json(HttpStatusCode.Created, Answer(paymentId, orderId));
        }
    }

    private static JsonObject Answer(Guid paymentId, Guid orderId) => new()
    {
        ["id"] = paymentId,
        ["orderId"] = orderId,
        ["orderNumber"] = "EC-0000000001",
        ["version"] = 2,
        ["status"] = "Processing",
        ["failureReason"] = null,
        ["amount"] = new JsonObject { ["amount"] = 1, ["currency"] = "EUR" },
        ["refund"] = null,
    };
}

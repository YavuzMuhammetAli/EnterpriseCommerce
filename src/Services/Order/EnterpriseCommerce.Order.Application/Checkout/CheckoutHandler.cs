using System.Collections.Concurrent;
using EnterpriseCommerce.Order.Application.Common;
using EnterpriseCommerce.Order.Application.Orders;
using EnterpriseCommerce.Order.Domain.Checkout;
using EnterpriseCommerce.Order.Domain.Orders;
using Microsoft.Extensions.Logging;

namespace EnterpriseCommerce.Order.Application.Checkout;

/// <summary>The outcome of a checkout request (ORDER_API_CONTRACT.md section 3).</summary>
public enum CheckoutStatus
{
    /// <summary>The order was created and its first saga step finished: it awaits payment or failed (<c>201</c>).</summary>
    Created,

    /// <summary>The order was created and is still being reserved (<c>202</c>).</summary>
    Accepted,

    /// <summary>A repeat of an accepted checkout with the same key and body: the order in its current state (<c>200</c>).</summary>
    Replayed,

    Invalid,
    IdempotencyKeyReused,
    CartVersionMismatch,
    CartEmpty,
    CartHasUnavailableItems,
    PriceChanged,
    ItemsUnavailable,
    CartAlreadyCheckedOut,
    CartUnavailable,
    CatalogUnavailable,
}

/// <summary>A line whose current Catalog price differs from the cart's.</summary>
public sealed record PriceChange(Guid ItemId, Money PreviousUnitPrice, Money UnitPrice);

public sealed record CheckoutResult(
    CheckoutStatus Status,
    OrderView? Order = null,
    IReadOnlyDictionary<string, string[]>? Errors = null,
    int CurrentVersion = 0,
    IReadOnlyList<Guid>? ItemIds = null,
    IReadOnlyList<PriceChange>? Changes = null,
    Guid? ExistingOrderId = null)
{
    public bool OrderExists => Status is CheckoutStatus.Created or CheckoutStatus.Accepted or CheckoutStatus.Replayed;
}

/// <summary>The inline first step of a new checkout, run by the request that created it (ADR-031 section 3, step 5).</summary>
public interface ICheckoutStepRunner
{
    /// <summary>Runs every due step of the order's saga while <paramref name="leaseOwner"/> holds its lease, then gives it up.</summary>
    Task RunAsync(Guid orderId, string leaseOwner, CancellationToken cancellationToken);
}

/// <summary>
/// Checkout (ADR-031 section 3): idempotency first, the cart at the reviewed version, Catalog's authoritative prices,
/// then one short transaction that records the pending order with its saga. No transaction is open while Cart or
/// Catalog is called, and every refusal before the order exists stores nothing.
/// </summary>
public sealed partial class CheckoutHandler(
    ICartCheckoutClient cart,
    ICatalogProductReader catalog,
    IOrderWriteGate gate,
    IOrderQueries queries,
    ICheckoutStepRunner steps,
    CheckoutSettings settings,
    ILogger<CheckoutHandler> logger)
{
    /// <summary>How long the creating request holds the saga for its inline step before the worker may take it.</summary>
    public static readonly TimeSpan InlineLease = TimeSpan.FromSeconds(60);

    public async Task<CheckoutResult> CheckoutAsync(string customerSubject, string idempotencyKey, int? cartVersion, string correlationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(customerSubject);
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        ArgumentException.ThrowIfNullOrEmpty(correlationId);

        if (cartVersion is not >= 1)
        {
            return Refused("invalid", new CheckoutResult(CheckoutStatus.Invalid, Errors: new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["cartVersion"] = ["The cart version is required: the version (ETag) of the cart you reviewed, a whole number of at least 1."],
            }));
        }

        var fingerprint = Fingerprint(cartVersion.Value);
        if (await ReplayAsync(customerSubject, idempotencyKey, fingerprint, cancellationToken) is { } replayed)
        {
            return replayed;
        }

        // 1. The cart at exactly the reviewed version (ADR-032 section 2). A concurrent request with the same key may
        //    have created its order and cleared the cart since the check above: it is replayed, never refused.
        var snapshot = await cart.GetSnapshotAsync(customerSubject, cartVersion.Value, correlationId, cancellationToken);
        switch (snapshot.Status)
        {
            case CartSnapshotStatus.VersionMismatch:
                return await ReplayAsync(customerSubject, idempotencyKey, fingerprint, cancellationToken)
                    ?? Refused("cart_version_mismatch", new CheckoutResult(CheckoutStatus.CartVersionMismatch, CurrentVersion: snapshot.CurrentVersion));
            case CartSnapshotStatus.Empty:
                return await ReplayAsync(customerSubject, idempotencyKey, fingerprint, cancellationToken)
                    ?? Refused("cart_empty", new CheckoutResult(CheckoutStatus.CartEmpty));
            case CartSnapshotStatus.Unavailable:
                return Refused("cart_unavailable", new CheckoutResult(CheckoutStatus.CartUnavailable));
        }

        var theCart = snapshot.Snapshot!;
        if (theCart.Lines.Where(line => !line.IsAvailable).Select(line => line.ItemId).ToList() is { Count: > 0 } unavailableInCart)
        {
            return Refused("cart_has_unavailable_items", new CheckoutResult(CheckoutStatus.CartHasUnavailableItems, ItemIds: unavailableInCart));
        }

        // 2. Catalog's current, authoritative product data: the price is fixed here (ADR-031 section 5).
        IReadOnlyDictionary<Guid, CatalogProduct?> products;
        try
        {
            products = await ReadProductsAsync(theCart, correlationId, cancellationToken);
        }
        catch (CatalogUnavailableException)
        {
            return Refused("catalog_unavailable", new CheckoutResult(CheckoutStatus.CatalogUnavailable));
        }

        var priced = Price(theCart, products);
        if (priced.Unavailable.Count > 0)
        {
            return Refused("items_unavailable", new CheckoutResult(CheckoutStatus.ItemsUnavailable, ItemIds: priced.Unavailable));
        }

        if (priced.Changes.Count > 0)
        {
            return Refused("price_changed", new CheckoutResult(CheckoutStatus.PriceChanged, Changes: priced.Changes));
        }

        // 3. One short transaction: the pending order, its lines and reservation request, and its leased saga.
        var leaseOwner = $"request:{Guid.NewGuid():N}";
        Guid orderId;
        try
        {
            orderId = await gate.ExecuteAsync("checkout", async (session, token) =>
            {
                var number = await session.NextOrderNumberAsync(token);
                var order = CustomerOrder.Place(
                    new PlaceOrder(
                        Guid.CreateVersion7(session.Now),
                        number,
                        customerSubject,
                        theCart.MerchantTenantId,
                        theCart.Currency,
                        theCart.CartId,
                        theCart.Version,
                        idempotencyKey,
                        fingerprint,
                        correlationId,
                        priced.Lines,
                        settings.ReservationLifetimeSeconds),
                    session.Now);
                session.Add(order, CheckoutSaga.Start(order.Id, session.Now, leaseOwner, session.Now + InlineLease));
                return WriteDecision.Commit(order.Id);
            }, cancellationToken);
        }
        catch (OrderWriteConflictException conflict) when (conflict.Conflict == OrderWriteConflict.IdempotencyKey)
        {
            // A concurrent request with the same key won: replay it, or refuse a different body.
            return await ReplayAsync(customerSubject, idempotencyKey, fingerprint, cancellationToken)
                ?? throw new InvalidOperationException("The idempotency key conflicted, but no order holds it.", conflict);
        }
        catch (OrderWriteConflictException conflict) when (conflict.Conflict == OrderWriteConflict.CartClaim)
        {
            // SQL Server reports one violated index: a same-key duplicate may surface as the cart claim.
            if (await ReplayAsync(customerSubject, idempotencyKey, fingerprint, cancellationToken) is { } replay)
            {
                return replay;
            }

            var existing = await gate.ExecuteAsync("checkout-claim", async (session, token) =>
                WriteDecision.Rollback(await session.FindCartClaimAsync(customerSubject, theCart.CartId, theCart.Version, token)), cancellationToken);
            return Refused("cart_already_checked_out", new CheckoutResult(CheckoutStatus.CartAlreadyCheckedOut, ExistingOrderId: existing));
        }

        LogPlaced(logger, orderId, correlationId);

        // 4. The first saga step inline, within its bounded calls; the worker takes over after the lease if it is cut off.
        await steps.RunAsync(orderId, leaseOwner, cancellationToken);

        var view = (await queries.GetAsync(customerSubject, orderId, CancellationToken.None))!;
        var status = view.Status == OrderStatus.Pending ? CheckoutStatus.Accepted : CheckoutStatus.Created;
        OrderMetrics.RecordCheckout(status == CheckoutStatus.Accepted ? "accepted" : view.Status == OrderStatus.AwaitingPayment ? "awaiting_payment" : "checkout_failed");
        return new CheckoutResult(status, view);
    }

    /// <summary>SHA-256 of the canonical request: a version tag and the cart version.</summary>
    public static byte[] Fingerprint(int cartVersion) =>
        CanonicalRequestHash.Compute("order-checkout/v1", cartVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private async Task<CheckoutResult?> ReplayAsync(string customerSubject, string idempotencyKey, byte[] fingerprint, CancellationToken cancellationToken)
    {
        if (await queries.FindByIdempotencyKeyAsync(customerSubject, idempotencyKey, cancellationToken) is not { } existing)
        {
            return null;
        }

        if (!existing.RequestFingerprint.AsSpan().SequenceEqual(fingerprint))
        {
            return Refused("idempotency_key_reused", new CheckoutResult(CheckoutStatus.IdempotencyKeyReused));
        }

        OrderMetrics.RecordCheckout("replayed");
        return new CheckoutResult(CheckoutStatus.Replayed, existing.Order);
    }

    private async Task<IReadOnlyDictionary<Guid, CatalogProduct?>> ReadProductsAsync(CartSnapshot theCart, string correlationId, CancellationToken cancellationToken)
    {
        var answers = new ConcurrentDictionary<Guid, CatalogProduct?>();
        await Parallel.ForEachAsync(
            theCart.Lines.Select(line => line.ProductId).Distinct(),
            new ParallelOptions { MaxDegreeOfParallelism = settings.CatalogParallelism, CancellationToken = cancellationToken },
            async (productId, token) => answers[productId] = await catalog.ReadAsync(productId, correlationId, token));
        return answers;
    }

    /// <summary>
    /// Prices every line from Catalog's answer: a line is unavailable when its product is not published, its variant is
    /// not active, the product changed merchant, or the answer cannot be stored; it changed when the price or currency
    /// differs from the cart's.
    /// </summary>
    private static (List<(ProductSnapshot Snapshot, int Quantity)> Lines, List<Guid> Unavailable, List<PriceChange> Changes) Price(
        CartSnapshot theCart, IReadOnlyDictionary<Guid, CatalogProduct?> products)
    {
        var lines = new List<(ProductSnapshot, int)>();
        var unavailable = new List<Guid>();
        var changes = new List<PriceChange>();
        foreach (var line in theCart.Lines)
        {
            if (products[line.ProductId] is not { } product
                || product.TenantId != theCart.MerchantTenantId
                || !product.ActiveVariants.TryGetValue(line.VariantId, out var variant)
                || ProductSnapshot.TryCreate(product.ProductId, variant.VariantId, variant.Sku, product.Name, variant.Options, product.ImageUrl, product.ImageAltText, variant.Price, variant.Currency) is not { } snapshot)
            {
                unavailable.Add(line.ItemId);
                continue;
            }

            if (snapshot.UnitPrice != line.UnitPrice || snapshot.Currency != line.Currency || snapshot.Currency != theCart.Currency)
            {
                changes.Add(new PriceChange(line.ItemId, new Money(line.UnitPrice, line.Currency), new Money(snapshot.UnitPrice, snapshot.Currency)));
                continue;
            }

            lines.Add((snapshot, line.Quantity));
        }

        return (lines, unavailable, changes);
    }

    private static CheckoutResult Refused(string outcome, CheckoutResult result)
    {
        OrderMetrics.RecordCheckout(outcome);
        return result;
    }

    [LoggerMessage(EventId = 5100, Level = LogLevel.Information, Message = "Order {OrderId} placed as pending (correlation {CorrelationId})")]
    private static partial void LogPlaced(ILogger logger, Guid orderId, string correlationId);
}

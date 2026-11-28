# ADR-032: Cart Checkout Hand-off to Order

- **Status:** Accepted (2026-11-28, by the project owner, with the Phase 7 plan)
- **Date:** 2026-11-28
- **Phase:** 7 (Order)
- **Related:**
  - [ADR-029](ADR-029-cart-service-design.md): the Cart design. Its "no internal endpoints" is amended here.
  - [ADR-030](ADR-030-cart-redis-cache-consistency.md): the cache. Completion uses the existing write path.
  - [ADR-031](ADR-031-order-service-and-checkout-saga.md): the checkout saga that calls these endpoints
  - [ADR-017](ADR-017-token-session-and-protocol-strategy.md): service tokens, per-service audiences
- **Amends:** [ADR-029](ADR-029-cart-service-design.md) section 10 ("Cart has no internal endpoints"), and CART_API_CONTRACT.md section 10's open row "An internal cart read for Order: decided in the checkout phase". ADR-029's status line points here.
- **Contract:** [CART_API_CONTRACT.md section 11](../api/CART_API_CONTRACT.md#11-internal-checkout-hand-off-for-order).

## Context

Order must turn the customer's cart into an order (ADR-031). It needs, in some form:

- **a consistent snapshot** of the cart at the version the customer reviewed
- **a way to empty the cart** once the order exists, without losing changes the customer made afterwards

The hand-off must protect against:

- another customer naming the cart
- the cart changing during checkout
- a replayed checkout, or two checkouts of one cart
- changes after the order accepted its snapshot

It must not use a distributed transaction or hold a Cart transaction while Order calls Catalog or Inventory. Order must also be able to finish the hand-off from its background worker after a restart, when no user token exists.

Cart today:

- serves only the storefront customer, identified by the token's `sub`
- has a version per cart, and optional `If-Match` on every mutation
- has no internal endpoint, no service audience and no events

## Decision

### 1. Two internal endpoints for the allow-listed `svc-order`

| Endpoint | Purpose |
|---|---|
| `POST /internal/v1/cart/checkout-snapshots` | Read the customer's cart **if and only if** it is at the expected version |
| `POST /internal/v1/cart/checkout-completions` | Clear the customer's cart **if and only if** it is still the checked-out cart at the checked-out version |

**Callers.** Every condition below must hold. Anything else answers `403`, and a token of another audience `401`:

- a service token (`ec_ptype=service`, `sub == client_id`, a `svc-` client)
- the new service audience `cart-api`
- the scope `svc.cart.checkout`
- a client in `Cart:Checkout:AllowedClientIds`, **empty by default**, accepting only `svc-` entries

**The customer is named in the body** (`customerSubject`), never in the URL, so it never appears in an access log.

- The allow-list is the authorization: the client is trusted for the customers it names, as Inventory trusts its reservation clients for tenants (ADR-026).
- Order takes the subject only from the customer's own validated token.

The Gateway never routes `/internal/**`.

### 2. The checkout snapshot: version-checked, read-only, no lock

Request: `{ "customerSubject": "<sub>", "cartVersion": 4 }`.

- **The cart at exactly `cartVersion`** answers `200` with the cart's ID, version, merchant, currency and every line. The lines carry their ID, product, variant, name, SKU, options, image, quantity, unit price and availability.
  - It is the representation of `GET /api/v1/cart`, read in one query.
- **Another current version** answers `409 cart-version-mismatch` with `currentVersion`. The cart changed after the customer reviewed it.
- **No cart, an expired cart or an empty cart** answers `422 cart-empty`.

**The snapshot takes no lock and changes nothing.** The cart may change right after it.

- Order's order then rests on the snapshot it accepted. A newer cart is a newer intent, which completion (section 3) leaves alone.
- **Two checkouts of one version are prevented in Order,** by its filtered unique index (customer, cart, cart version) (ADR-031 section 3). Cart needs no checkout state.

### 3. The checkout completion: version-conditional clear

Request: `{ "customerSubject": "<sub>", "cartId": "<guid>", "cartVersion": 4 }`.

- **The same cart at that version** is cleared through Cart's existing `Clear` command with the version as its `If-Match`. That is the same transaction, concurrency token and cache write-through as `DELETE /api/v1/cart/items`.
- **The answer is always `200`,** with `outcome`:
  - `cleared`
  - `cartChanged`: another version or another cart. Nothing is changed: the customer's later changes are kept.
  - `noCart`: no cart, or an expired one
- **The call is idempotent by its condition.** A repeat after a lost answer finds a newer version, or no lines, and changes nothing.
- **When it is called** (ADR-031 section 6): right after the `Pending` order commits, then by Order's worker, at most 5 times. Completion is best effort. A failure is logged and counted in Order, never compensated.

**The cart is cleared when the order is created, not when payment succeeds** (owner decision). A checkout that fails afterwards does not restore the cart: the order's lines show what the customer had chosen.

### 4. Cart's authentication change

- The JWT bearer setup accepts the user audiences **and** `cart-api`.
- **The customer policy is unchanged**: storefront user tokens only. A service token on a customer endpoint now answers **`403`** instead of `401`, which the contract records.
- Nothing about cart ownership changes.

### 5. No schema change

The endpoints use the existing tables, version and `Clear` command. Cart gets no migration, no status column and no event.

## Consequences

- **Positive:**
  - The hand-off is two small, idempotent reads and writes. Order can finish it from a background worker after a restart.
  - The customer sees exactly the cart they reviewed turned into an order, or a `409` that says it changed.
- **Positive:**
  - Concurrent changes after the snapshot are never lost: completion clears only the checked-out version.
  - No lock and no checkout state exist in Cart.
- **Negative:**
  - Cart gains an internal surface and a service audience, so its token setup is no longer customer-only.
  - A service token on a customer endpoint changes from `401` to `403`.
- **Negative:** a cart that changed after its snapshot stays as it is, with possibly the same items as the order. The customer removes them. This is the price of never locking the cart.

## Alternatives considered

- **Relaying the customer's storefront token from Order to Cart's public endpoints** (`GET /api/v1/cart`, `DELETE /api/v1/cart/items` with `If-Match`): no Cart change. But Order's worker has no token after a restart, so completion could not be recovered, and Order would handle user tokens beyond its own request. Rejected by the owner.
- **A checkout lock in Cart** (a status column, a migration, and mutations answering `409` while locked): the strongest protection, but it changes Cart's schema and the behaviour of every mutation, and a lock that Order fails to release needs a lease. Order's unique claim already prevents duplicate orders. Rejected by the owner.
- **An immutable snapshot copy stored in Cart:** a second representation of the cart with its own retention, and Order stores the snapshot anyway. Rejected.
- **Cart events consumed by Order:** Cart publishes no events, and an event cannot answer "is this the version the customer reviewed?" synchronously. Rejected.
- **The subject in the URL** (`/internal/v1/cart/customers/{subject}/...`): it would appear in access logs. Rejected for the body.

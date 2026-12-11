# ADR-031: Order Service and the Checkout Saga

- **Status:** Accepted (2026-11-28, by the project owner, with the Phase 7 plan). Sections 2, 6, 8 and 9 amended, and section 10 resolved, by [ADR-035](ADR-035-checkout-payment-and-order-confirmation.md) (2026-11-29, Phase 8). Section 9's statement that Order exposes no internal endpoint is amended by [ADR-038](ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md) (2026-12-05, Phase 9): the fulfillment snapshot. Section 9 is amended again by [ADR-043](ADR-043-notification-recipient-resolution.md) (2026-12-11, Phase 10): Order's second internal endpoint, the notification context for `svc-notification`.
- **Date:** 2026-11-28
- **Phase:** 7 (Order)
- **Related:**
  - [ADR-003](ADR-003-database-per-service.md) and [ADR-011](ADR-011-per-service-data-store-assignment.md): Order owns its own SQL Server database
  - [ADR-009](ADR-009-selective-cqrs.md) and [ADR-010](ADR-010-no-mandatory-event-sourcing.md): selective CQRS, no event sourcing, no mediator
  - [ADR-013](ADR-013-saga-based-workflow-coordination.md): checkout is a saga orchestrated by Order. This ADR is its detailed design.
  - [ADR-014](ADR-014-logical-tenant-isolation.md): a tenant ID is not proof
  - [ADR-017](ADR-017-token-session-and-protocol-strategy.md): storefront user tokens, `svc-` service clients, local validation
  - [ADR-024](ADR-024-catalog-service-design.md): Catalog owns list prices
  - [ADR-026](ADR-026-inventory-service-design.md): Inventory owns reservations and their expiry
  - [ADR-029](ADR-029-cart-service-design.md): Cart owns the cart; prices in it are indicative
  - [ADR-032](ADR-032-cart-checkout-hand-off-to-order.md): the cart hand-off
  - [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md): events and the inbox
- **Amends:**
  - [ADR-013](ADR-013-saga-based-workflow-coordination.md) rule 3, and the state list of PROJECT_DECISIONS section 8 (section 2 below). ADR-013's status line points here.
- **Resolves:**
  - the PROJECT_DECISIONS section 13 row "Saga state machine, timeouts and retry policies"
  - ADR-013 rule 9's deferred items for checkout. No saga library is used.
  - for Order, the PHASE_4_CATALOG.md section 15 row "Internal product reads for Cart and Order (snapshots)": Order needs no internal read (section 5)
- **Design and evidence:** [PHASE_7_ORDER.md](../architecture/PHASE_7_ORDER.md). **Contract:** [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md). **Operations:** [ORDER_OPERATIONS.md](../operations/ORDER_OPERATIONS.md).

## Context

SERVICE_CATALOG section 6 gives Order these responsibilities:

- the order lifecycle and its state transitions
- checkout orchestration and checkout failure handling
- immutable order snapshots
- cancellation workflows

ADR-013 chose orchestration by Order, with explicit states and compensation. It deferred the state machine, the timeouts and the retries to "the checkout design phase", and forbids saga code before that design is approved.

**Payment is the next phase (Phase 8) and does not exist.** ADR-013 rule 4 allows `OrderConfirmed` only after stock is reserved **and** payment has succeeded. Phase 7 therefore cannot confirm any order, and it must not pretend a payment.

Facts read from the accepted contracts and the code:

- **Inventory** ([INVENTORY_API_CONTRACT.md section 7](../api/INVENTORY_API_CONTRACT.md#7-internal-reservations)):
  - One reservation holds 1 to 50 lines of distinct variants and is **all or nothing**.
  - It is idempotent per (client, tenant, `Idempotency-Key`). A repeated request answers `200` with the reservation **in its current state**. The request fingerprint covers the lines, `reference` and the raw `expiresInSeconds`.
  - There is no lookup by key or by reference, and a reservation is visible only to its creator.
  - The lifetime is 60 seconds to `MaxLifetime` (1 hour by default), with a default of 15 minutes, on Inventory's database clock.
  - Commit and release are idempotent transitions. A release of an expired or overdue reservation answers `200` with status `Expired`. A `GET` does not expire lazily.
  - `ReservationExpired` is published on `inventory.events`, with the owner's `reference`.
- **Catalog** ([CATALOG_API_CONTRACT.md section 2.2](../api/CATALOG_API_CONTRACT.md#22-read-a-published-product)):
  - The anonymous `GET /api/v1/catalog/products/{id}` returns a published product's active variants with `price {amount, currency}` and its `tenantId`.
  - Amounts are decimals greater than 0 and at most 1,000,000,000, with at most 2 decimals, in `EUR`, `USD`, `GBP` or `TRY`, one currency per product.
  - There is no batch read. The internal variant verification (ADR-027) returns no price.
- **Cart** (ADR-029): one cart per storefront subject, one merchant and one currency, at most 50 lines of distinct variants, quantities from 1 to 99, a version. Its prices are indicative.

## Decision

### 1. Service and data ownership

- `EnterpriseCommerce.Order` uses the four-layer structure (ADR-002) and its own SQL Server database `OrderDatabase` (ADR-011). It reads no other service's database.
- **Order owns:**
  - orders, their lines, totals and status history
  - checkout idempotency
  - the checkout saga's state and attempts
  - its record of each Inventory reservation
  - its outbox and its processed-event records
- **Order never owns** stock, reservations, prices, products, carts, credentials, memberships or payments. It stores **snapshots** and **references** only.

### 2. The public order status (amends ADR-013 rule 3)

ADR-013 rule 3 named four states: pending (draft), confirmed, checkout failed and cancelled. Without a payment step, an order with reserved stock waits for a payment that is not yet possible, and a reservation can expire while it waits. This ADR refines the set:

| Status | Meaning | Terminal |
|---|---|---|
| `Pending` | The order is recorded and checkout is in progress: Order is reserving stock. ADR-013's *pending (draft)*. | no |
| `AwaitingPayment` | Every line's stock is reserved until `paymentDueAt`. The order waits for a payment result. | no |
| `CheckoutFailed` | No stock is held for the order: refused, unavailable, or given up | yes |
| `Cancelled` | The customer cancelled while the order awaited payment | yes |
| `Expired` | The payment window ended, or the reservation expired, before a payment result | yes |
| `Confirmed` | **Reserved for Phase 8.** Stock reserved, payment succeeded, reservation committed (ADR-013 rule 4). No Phase 7 transition leads here. | no |

- The set is **open** in the contract: a client treats an unknown value as not actionable.
- **Terminal states never reopen.** A late event or a retried step leaves a terminal order unchanged.
- **Transitions:**
  - `Pending` → `AwaitingPayment` or `CheckoutFailed`
  - `AwaitingPayment` → `Cancelled` or `Expired`, and in Phase 8 `Confirmed`
- `failureReason` (`CheckoutFailed`) and `closedReason` (`Cancelled`, `Expired`) are open sets:
  - `failureReason`: `InsufficientStock`, `ItemNotStocked`, `InventoryUnavailable`, `ReservationExpired`
  - `closedReason`: `CustomerRequested`, `PaymentWindowElapsed`, `ReservationExpired`
- **Public status, saga state, reservation status and payment status are four different things.** The customer sees the order status only. The saga state is internal (section 6). The reservation status is Inventory's, mirrored for reconciliation. A payment status will belong to Payment (Phase 8).

### 3. Checkout: one order per accepted checkout

`POST /api/v1/orders` with `Idempotency-Key` and `{ "cartVersion": n }`. The steps:

1. **Idempotency first.**
   - The key is 1 to 100 of `A-Z a-z 0-9 . _ : -`, the repository's convention, and it is scoped per customer subject.
   - The fingerprint is SHA-256 over the canonical request (`order-checkout/v1`, the cart version).
   - An existing order with the same key and fingerprint is returned in its current state (`200`). The same key with another fingerprint answers `422 idempotency-key-reused`.
2. **The cart snapshot** comes from Cart's internal checkout snapshot, at exactly the version the customer reviewed (ADR-032).
   - Another version answers `409 cart-version-mismatch`, an empty cart `422 cart-empty`.
   - A line Cart already marks as not available answers `409 cart-has-unavailable-items`.
3. **Catalog revalidation** (section 5) fixes the price.
4. **One short transaction** writes the `Pending` order, its lines, its first status change, the saga and the reservation record. The saga starts in `ReservingStock`, leased to the request.
   - **A concurrent duplicate** with the same key loses on the unique index (customer, key). It re-reads the winner and replays it.
   - **A second checkout of the same cart version** (another key) loses on the filtered unique index (customer, cart, cart version) of active claims. It answers `409 cart-already-checked-out` with the order ID.
5. **After the commit,** the request runs the cart completion (ADR-032) and the first `ReservingStock` attempt inline, within the Inventory timeout.
6. **The answer:**
   - `201` with the order when the step finished, now `AwaitingPayment` or `CheckoutFailed`
   - `202` with `Pending` when it did not. The saga continues in the worker.

**Every refusal before step 4 stores nothing.** The key stays reusable: the customer refreshes the cart and submits again with the same key. **An accepted checkout binds the key for the order's lifetime** (the repository convention). A client that wants a new attempt after a terminal failure uses a new key.

### 4. Money

- Amounts are `decimal`, stored as `decimal(19,2)`, never floating point.
- Catalog's prices have at most 2 decimals, quantities are whole numbers, and the line total is `unit price × quantity`. The subtotal is the sum of the line totals. **Every amount is therefore exact, and no rounding ever happens.**
  - A unit price with more decimals is refused, never rounded.
  - The bounds (50 lines × 99 × 1e9) fit `decimal(19,2)`.
- **One currency per order:** the cart's, which every line must have at Catalog. The codes are `EUR`, `USD`, `GBP` and `TRY`.
- **Total = subtotal.** No tax, shipping, discount or coupon rule exists, and none is invented.

### 5. Prices and the snapshot boundary

- **Catalog is the authority.** For every distinct product of the cart snapshot, Order calls the public product read: up to 4 in parallel, each with a 3-second timeout and the correlation ID propagated. It checks that:
  - the product is published and its `tenantId` is the cart's merchant
  - the variant is active
  - the price and currency equal the cart line's
- **Outcomes:**
  - An unpublished product, a missing or inactive variant, or another merchant answers `422 items-unavailable` with the cart item IDs.
  - A different price or currency answers `409 price-changed` with each line's previous and current price. **Nothing is reserved and no order exists.** The customer acknowledges by refreshing the cart (Cart's `POST /api/v1/cart/refresh` creates a new version with the new prices) and submitting that version.
  - Any Catalog failure answers `503 catalog-unavailable`.
- **The snapshot boundary.**
  - **The order's prices are fixed by the Catalog reads of the accepted checkout request.**
  - The order line stores the product name, SKU, variant options, the first image reference, the unit price, the currency and the quantity. These never change afterwards (ADR-013 rule 5).
  - A price change committed in Catalog after those reads does not affect the order.
  - The system does not claim that a price cannot change between a read and the order's commit. The read is the accepted boundary.
- **No internal Catalog read is added.** The public read carries everything Order snapshots, which resolves the PHASE_4 row for Order.

### 6. The checkout saga

**Orchestration in Order, persisted in SQL Server, with no saga library.** A `CheckoutSagas` row per order holds:

- the state, the attempts and the next attempt time
- a lease (owner and expiry)
- the step start time, the last attempt and the last failure category
- the cart completion state
- the timestamps and a row version

An append-only `CheckoutSagaAttempts` table records every step and compensation attempt with its outcome.

**One reservation per order.**

- **The mapping is deterministic.** The order's distinct variants and quantities become the reservation's lines.
- **The key and reference are `order-{orderId}`.** `expiresInSeconds` is the configured payment window (15 minutes by default, at most Inventory's `MaxLifetime`).
- **The request is persisted** (`OrderReservations`) before the first call, so every retry sends **the identical request**.
- **Inventory cannot fail part of a reservation.** A partial multi-line reservation is impossible, and compensation is needed only after a reservation succeeded.

| State | Action | Outcomes |
|---|---|---|
| `ReservingStock` | Create the reservation | `Active`: the order becomes `AwaitingPayment` with `paymentDueAt = expiresAt`, the reservation is recorded, and the saga moves to `AwaitingPayment`. **`409 insufficient-stock`** or **`422 inventory-item-not-found`**: the order becomes `CheckoutFailed`, and the saga moves to `Completed`. **A replayed non-active reservation** (`Expired`): `CheckoutFailed` (`ReservationExpired`), `Completed`. **Transient** (timeout, `5xx`, transport, `401`/`403`): retried with backoff; once `ReservationTimeout` (2 minutes) has passed since the step started, the order becomes `CheckoutFailed` (`InventoryUnavailable`) and the saga moves to `ResolvingUnconfirmedReservation`. **A contract defect** (`400`, `422 idempotency-key-reused`, answer lines that differ from the request): `Stuck`. |
| `ResolvingUnconfirmedReservation` | Send the identical create again, then release what it returns | It learns whether an earlier attempt reserved stock. `Active` is released, then `Completed`. A definitive refusal means nothing was reserved: `Completed`. Transient failures retry until `Stuck`. |
| `AwaitingPayment` | A timer at `expiresAt` + `ExpiryGrace` (30 s) | At the deadline Order releases the reservation. `200` (`Released` or `Expired`): the order becomes `Expired` (`PaymentWindowElapsed`), `Completed`. A `ReservationExpired` event before the deadline: `Expired` (`ReservationExpired`), `Completed`. A customer cancellation: the order becomes `Cancelled` at once, and the saga moves to `ReleasingReservation`. |
| `ReleasingReservation` | Release the reservation | `200` (`Released` or `Expired`): `Completed`. `409 reservation-committed` or `404`: impossible for Order in Phase 7, so `Stuck`. Transient failures retry. |
| `Completed` | none | Final |
| `Stuck` | none | Automatic work stops. The health check is `Degraded` and a metric reports it. An operator requeues the saga after fixing the cause ([ORDER_OPERATIONS.md](../operations/ORDER_OPERATIONS.md)). |

- **Retries:** exponential backoff from 1 second, doubling up to a 5-minute cap, with jitter. After `MaxAttempts` (50) the saga becomes `Stuck`. The attempt counter restarts when the saga enters a new state.
- **A `Stuck` saga is never hidden.** It has a health check, a gauge, the attempt history and a runbook. A reservation of a `Stuck` saga still ends through Inventory's own expiry at its `expiresAt` at the latest, and the documentation says so; the saga does not assume it.
- **Release before payment is the only compensation in Phase 7.** Commit belongs to Phase 8.
- **Every remote call is idempotent:**
  - create, by the key and the identical request
  - release, as a state transition

  A repeated step after a crash, a lost lease or a lost answer is therefore safe. **A lost answer is never interpreted:** a timeout of a release is retried, and the answer of the retry is the truth.

**The cart completion** is an independent column of the saga (`Pending`, `Done`, `Abandoned`).

- It is attempted once inline after the order commits, then by the worker, at most 5 times.
- It neither blocks nor compensates the order. A cart that changed after the snapshot keeps its newer contents (ADR-032).

### 7. Execution, recovery and concurrency

- **Short transactions.** No transaction is open while Cart, Catalog, Inventory or Kafka is called. A remote call and a local write are never treated as atomic: every gap between them is recovered by repeating the idempotent call.
- **A state transition** is one transaction. It locks the order row (`UPDLOCK, ROWLOCK`), then the saga row (a fixed order), re-reads them, applies the domain decision, writes the status change and the attempt record, adds the outbox rows (ADR-033) and commits. The order's `Version` increases on every transition.
- **The worker runs on every instance, with no leader.** It claims due sagas in batches of 20 with `UPDATE TOP (n) ... WITH (UPDLOCK, READPAST, ROWLOCK)`, setting a 60-second lease on SQL Server's clock, the same technique as Inventory's expiry worker.
  - A claim requires the saga to be due, not `Stuck`, not completed, and its lease free or expired.
  - A result is written only while the lease is still the writer's. A lost lease discards the result: the next owner repeats the idempotent call.
  - Up to 4 steps run in parallel per instance.
  - On shutdown the worker takes no new batch and lets the steps in flight finish within the host's timeout. A step that was cut off is repeated after its lease expires.
- **A process restart loses nothing.** Every accepted checkout and every pending compensation is a row with a due time.

### 8. Cancellation

- **A customer may cancel an order that awaits payment.**
  - The order becomes `Cancelled` in one transaction, which emits `OrderCancelled` (ADR-033), and the saga moves to `ReleasingReservation`.
  - The answer is `200` with the order. A repeated cancellation also answers `200`.
- **No other state may be cancelled:** `409 order-not-cancellable`.
  - A `Pending` order is still being reserved. The customer waits for the outcome.
- **Cancellation is a business decision, effective at once.** Releasing the stock is internal compensation that follows asynchronously. The contract states this, and an unreleased reservation is visible to operators only.
- **Cancelling a confirmed order** is a separate workflow (ADR-013 rule 6). It arrives with Payment (refund) and Fulfillment.

### 9. Authorization

- **Customer endpoints** accept storefront user tokens only:
  - audience `ec-storefront` (`Order:Authentication:UserAudiences`)
  - `ec_ptype=user`, a non-empty `sub`, and a client that is not a `svc-` client

  This is the same rule as Cart. The owner of every order is the token's `sub`. No request names a customer, a merchant, a price, a total, a reservation or a status.
- **Another customer's order answers `404`,** indistinguishable from an unknown order.
- **Outbound calls use the service client `svc-order`** (`private_key_jwt`, ADR-017):
  - scope `svc.cart.checkout` (audience `cart-api`) for Cart (ADR-032)
  - scope `svc.inventory.reservations` (audience `inventory-api`) for Inventory

  Catalog's public read is anonymous. Each target's allow-list is empty by default; `svc-order` is added by deployment configuration only.
- **No internal endpoint is exposed by Order** in Phase 7, and nothing about the saga is public.

### 10. Phase 8 integration point (not implemented)

Payment will:

1. learn of a payable order from `OrderAwaitingPayment` (ADR-033): its number, total, currency and `paymentDueAt`
2. stop collecting for an order on `OrderCancelled` or `OrderExpired`
3. report a payment result to Order through a contract designed in Phase 8, an event or a command, with its own idempotency (the payment's identity)
4. on success while the order awaits payment, have Order **commit** the reservation, then move the order to `Confirmed` and publish `OrderConfirmed`. On failure, have Order release it and close the order.

Duplicate payment results are deduplicated by Order's inbox (ADR-033), or by the command's idempotency key. **A payment result after the order is closed** (cancelled or expired) never reopens it. Phase 8 must define its refund or void path.

The 15-minute payment window, at most 1 hour (Inventory's `MaxLifetime`), is a **production gate**: no reservation extension exists, and none is invented.

## Consequences

- **Positive:**
  - Every checkout outcome is deterministic and recoverable from SQL Server alone. A crash between any two steps repeats an idempotent call.
  - Inventory's all-or-nothing reservation keeps compensation to one release per order.
- **Positive:**
  - Price changes are never charged silently: the customer acknowledges them through the cart.
  - Order lines are immutable snapshots of Catalog's answer.
- **Positive:** no lock, saga library or distributed transaction is introduced. The lease uses the same SQL technique as Inventory's expiry worker.
- **Negative:**
  - A checkout calls Cart once, Catalog once per distinct product (at most 50), and Inventory once.
  - Catalog's or Cart's unavailability refuses checkout (`503`).
  - Inventory's unavailability leaves the order `Pending` for up to 2 minutes before it fails.
- **Negative:**
  - The 15-minute window is short for a real payment.
  - A `Stuck` saga needs an operator. Its reservation is still bounded by Inventory's expiry.
- **Negative:** the cart is cleared when the order is created (ADR-032). A checkout that fails afterwards does not restore it, and the customer re-adds the items (the order's lines show them).

## Alternatives considered

- **Four public states only** (`AwaitingPayment` as a sub-state of `Pending`, expiry as a cancellation reason): fewer states, but a client could not tell "being reserved" from "pay now", or "you cancelled" from "too late". Rejected by the owner.
- **One reservation per order line:** a partial failure would need compensation of the successful lines. Inventory already reserves atomically. Rejected.
- **A random idempotency key per attempt:** a lost answer would leave an unknown reservation. Rejected for the deterministic `order-{orderId}`.
- **Charging the new price silently, or ignoring Cart's price:** the customer would pay an amount they never saw. Rejected for `409 price-changed`.
- **Reserving before the order exists:** a crash after the reservation would leave stock held for no order. Rejected: the order is persisted first.
- **An in-memory saga, or a saga library** (MassTransit state machines, Wolverine): the first loses work on restart, and the libraries bring a framework the ADR-023 review rejected. Rejected.
- **A leader-elected worker:** saga steps need no global order, and `READPAST` leases are safe across instances. Rejected as unnecessary.
- **Holding the order `Pending` until Inventory answers, however long:** the customer would wait forever during an outage. Rejected for the 2-minute give-up with a resolution step.
- **Inventing a reservation extension, or a lookup by reference:** neither exists in Inventory's contract. Rejected; the identical create is the lookup.

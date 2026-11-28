# Phase 7: Order

- **Status:** in progress (authorized 2026-11-28). This document is completed with the evidence as the milestones land.
- **Decisions:**
  - [ADR-031](../decisions/ADR-031-order-service-and-checkout-saga.md): the Order design and the checkout saga
  - [ADR-032](../decisions/ADR-032-cart-checkout-hand-off-to-order.md): the cart hand-off
  - [ADR-033](../decisions/ADR-033-order-integration-events-and-the-inbox-consumer.md): Order's events and the inbox consumer
- **Contracts:**
  - [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md)
  - [ORDER_EVENTS.md](../events/ORDER_EVENTS.md)
  - Cart's internal hand-off: [CART_API_CONTRACT.md section 11](../api/CART_API_CONTRACT.md#11-internal-checkout-hand-off-for-order)
- **Operations:** [ORDER_OPERATIONS.md](../operations/ORDER_OPERATIONS.md).

## 1. Inputs and scope

**Inputs:**

- the owner's Phase 7 authorization of 2026-11-28, and the owner's four plan decisions:
  - separate statuses
  - Cart internal endpoints
  - bounded attempts, then dead-lettering
  - clearing the cart when the order is created
- SERVICE_CATALOG section 6
- PROJECT_DECISIONS sections 8, 9 and 13
- ADR-013, ADR-023, ADR-026, ADR-028 and ADR-029
- PHASE_3_S4_EVENT_FLOW.md section 8 (the consumer acceptance tests)
- the Identity, Cart, Catalog, Inventory, Gateway and messaging implementations, which were read rather than assumed

**In scope:**

- the Order service: four layers under `src/Services/Order`, with its own SQL Server database
- the checkout saga, with durable compensation and recovery
- the Inventory reservation orchestration
- the Cart hand-off endpoints
- Catalog price revalidation
- the order outbox and events
- the inbox consumer building block and Order's `ReservationExpired` consumer
- the customer API, the Gateway route, the topics, the development client `svc-order`, and the tests and measurements

**Out of scope, by the authorization and the ADRs:**

- payment, `Confirmed`, and the cancellation of confirmed orders (Phase 8)
- fulfillment and notifications
- tax, shipping, discounts and addresses
- guest and multi-merchant checkout
- merchant and administrative order views

## 2. Architecture

| Layer | Contents |
|---|---|
| `Order.Domain` | The `Order` aggregate (lines, money, status, history), the `CheckoutSaga` state machine, the reservation record, domain events |
| `Order.Application` | Checkout, the saga step executor, cancellation, queries, the `ReservationExpired` applier, ports for Cart, Catalog, Inventory and the stores, settings and metrics |
| `Order.Infrastructure` | EF Core and SQL Server, the HTTP clients with the `svc-order` token provider, the saga worker, the outbox mapper, the inbox handler |
| `Order.Api` | Endpoints, security, problems, health |

**Dependencies:**

- Cart: internal, `svc.cart.checkout`
- Catalog: the public read, anonymous
- Inventory: internal, `svc.inventory.reservations`
- SQL Server
- Kafka, through `BuildingBlocks.Messaging`

Kafka is optional for reads and checkout.

## 3. Checkout and saga

See [ADR-031](../decisions/ADR-031-order-service-and-checkout-saga.md) sections 3 to 8. The evidence follows in section 9.

## 4. Failure scenarios and their deterministic behaviour

| # | Scenario | Behaviour |
|---|---|---|
| 1 | Cart cannot be read | `503 cart-unavailable`. Nothing is stored, and the key stays reusable. |
| 2 | The cart changed during checkout | `409 cart-version-mismatch` before an order exists. A change after the snapshot leaves the order on its snapshot, and the completion keeps the newer cart (ADR-032). |
| 3 | A Catalog product is unavailable | `422 items-unavailable`. Nothing is stored. |
| 4 | A Catalog price changed | `409 price-changed` with the changes. Nothing is stored, and the customer refreshes the cart. |
| 5 | Catalog is unavailable | `503 catalog-unavailable`. Nothing is stored. |
| 6 | The reservation is refused | `CheckoutFailed` (`InsufficientStock` or `ItemNotStocked`). Inventory reserved nothing (all or nothing). |
| 7 | Inventory times out after creating the reservation | The identical request is repeated and returns the reservation (`200`, its current state). |
| 8 | SQL Server commits, but the answer is lost | A repeat with the same key returns the order in its current state. |
| 9 | Crash after the remote reservation, before it is recorded | The saga's lease expires, and the worker repeats the identical create. |
| 10 | Crash after the reservation is recorded, before continuing | The order is already `AwaitingPayment`, and the saga's deadline drives the next step. |
| 11 | Outbox publish fails | The rows stay pending, and the relay retries with backoff and halts on a poison row (ADR-023). |
| 12 | The reservation expires | The saga deadline releases (answer `Expired`), or the event arrives first. Either way the order becomes `Expired`. |
| 13 | A compensation release is retried | Release is an idempotent transition, retried with backoff until `Stuck`. |
| 14 | Compensation succeeds, but the acknowledgement is lost | The repeated release answers `200` with the same terminal status. |
| 15 | A duplicate Kafka event | The inbox key (`Consumer`, `EventId`) rolls it back without effect. |
| 16 | An unsupported event version | Acknowledged without a record and logged (ADR-023 section 7). |
| 17 | A malformed event | Dead-lettered with its reason. |
| 18 | A late event after cancellation | A no-op on the terminal order, or the completion of a pending release. Recorded. |
| 19 | Two checkout requests race for one cart | The filtered unique claim: one order, then `409 cart-already-checked-out`. |
| 20 | Two identical idempotent requests race | The unique key: one order, and the other request replays it. |

## 5. Production gates (draft, completed at closure)

- **The payment window** is 15 minutes, at most Inventory's `MaxLifetime` (1 hour). No reservation extension exists.
- **The deployment registration** of `svc-order` in Identity, and in the allow-lists of Cart (`Cart:Checkout:AllowedClientIds`) and Inventory (`Inventory:Reservations:AllowedClientIds`).
- **Production topic settings** for `order.events` and `order.inventory-reservations.dlt`, and mutual TLS.
- **A metrics exporter** (the observability phase).

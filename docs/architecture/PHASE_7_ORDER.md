# Phase 7: Order

- **Status:** **implemented** (authorized and implemented 2026-11-28). Tested locally against SQL Server 2022 and Kafka (Compose). Not CI-verified until pushed, and not production-verified. No payment exists, so no order is confirmed (Phase 8).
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
| `Order.Domain` | The `CustomerOrder` aggregate (lines, money, status, history, reservation record), the `CheckoutSaga` state machine and its policy, domain events |
| `Order.Application` | The checkout handler, the saga step runner, cancellation, queries, the write gate port, ports for Cart, Catalog and Inventory, settings and metrics |
| `Order.Infrastructure` | EF Core and SQL Server (write gate, queries, migrations), the HTTP clients with the `svc-order` token provider, the saga worker and its claim store, the outbox mapper, the `ReservationExpired` handler |
| `Order.Api` | Endpoints, security, problems, health |

**Dependencies:**

- Cart: internal, `svc.cart.checkout`
- Catalog: the public read, anonymous
- Inventory: internal, `svc.inventory.reservations`
- SQL Server
- Kafka, through `BuildingBlocks.Messaging`

Kafka is optional for reads and checkout.

## 3. Checkout and saga

See [ADR-031](../decisions/ADR-031-order-service-and-checkout-saga.md) sections 3 to 8. The evidence follows in section 6.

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

## 5. Milestones and commits

| Milestone | Commits |
|---|---|
| M1: decisions and contracts | `aae56b4` docs(order): ADR-031 to ADR-033, the API and event contracts, schemas and samples, PROJECT_DECISIONS sections 8, 9 and 13 |
| M2: foundation | `0f52be2` feat(order): the four projects, the host, authentication, health, the architecture-test lists, the test projects |
| M3: domain and persistence | `6d599a0` feat(order): the aggregate, the saga state machine, SQL Server mapping, the migration `InitialOrderSchema` |
| M4: Cart and Catalog | `74a1a31` feat(cart): the checkout hand-off endpoints; `c490d24` test(catalog): the public product fields Order depends on |
| M5: Inventory and the saga | `8d1cae9` test(inventory): the reservation contract Order depends on; `2cce8b6` feat(order): checkout through Cart, Catalog and Inventory with a durable saga |
| M6: messaging | `4bf27bf` feat(messaging): the inbox consumer building block; `b6e4675` feat(order): `ReservationExpired` through the inbox; `d3f21e7` deploy(kafka): the Order topics |
| M7: API and Gateway | `4a75adf` feat(order): the customer order API; `d44dfd7` feat(gateway): the Order route |
| M8: development client | `3e76a22` chore(dev): the `svc-order` development client |
| M9: measurements and closure | `b8857d4` test(order): the opt-in measurements; the closing documentation commit |

Every commit was built on its own (Release, 0 warnings) before closure.

## 6. Test strategy and evidence

All tests ran in the `mcr.microsoft.com/dotnet/sdk:10.0.301` container on the Compose network, as CI does. Windows Smart App Control blocks freshly built test assemblies on the development host. The infrastructure was SQL Server 2022, Kafka (KRaft), MongoDB 8.0 and both Redis instances, with `EC_REQUIRE_INFRA_TESTS=true`, so no infrastructure test could skip silently.

**Order's own suites:**

| Project | Tests | What they prove |
|---|---|---|
| `Order.UnitTests` | 148 | The aggregate's invariants (lines, quantities, currency, exact money, totals), the transition matrix and terminal protection, the saga's decision table for every step outcome, the retry policy, the event mapper against the committed schemas and samples (Corvus, test-only), the service-client answer classification, the security and startup validation, and the hand-written `ReservationExpired` validation against Inventory's committed schema on a corpus |
| `Order.IntegrationTests` | 137, of which 7 are opt-in measurements | See below |

**Integration tests by area:**

- **Checkout** (`CheckoutApiTests`, `OrderReadAndSecurityTests`, `CancellationApiTests`): idempotency (same key, different request, concurrent identical requests, other customers, replay after a lost answer), the cart race and version mismatch, empty and unavailable carts, every Catalog refusal (missing, unpublished, inactive, price and currency changed, timeout, `5xx`, malformed answer), authorization (no token, wrong audience, a service token, another customer's order), paging and cancellation.
- **The saga** (`SagaRecoveryTests`): every gap between a remote call and its local write, lost answers, timeouts before and after the remote commit, the reservation timeout followed by the resolving release, the deadline expiry, a stuck saga and its documented SQL requeue, a restarted host, and two workers on one database that never run one step twice.
- **Persistence** (`MigrationTests`, `PersistenceTests`): both migrations apply, down and up; the model has no pending changes; the rollback guards (50200, 50203) refuse to drop orders or processed-event records; the append-only triggers; the constraints.
- **Messaging, on a real broker** (`Kafka/`):
  - `ReservationExpiredConsumerTests`:
    - an awaiting order expires, and publishes `OrderExpired` caused by the consumed event
    - a pending order whose reservation expired before it was recorded fails checkout, with the reservation recorded
    - a late event after cancellation ends the compensation without changing the order
    - foreign, unknown, other-tenant and other-reservation facts are recorded no-ops
    - a duplicate is applied once
    - other Inventory events, and unsupported or non-selected versions, are acknowledged without a record
    - eight malformed variants are dead-lettered with their bytes, headers and reason
    - an unknown status is logged, and the event type decides the effect
    - a transient database failure blocks and retries, and is never dead-lettered
    - a poison message is dead-lettered after the configured attempts
    - a restarted consumer continues from its committed offsets
  - `ConsumerAcceptanceTests`:
    - **C1, C2, C3a and C3b in both arrival orders**, each against fresh state (its own topic and group), with the same projection, record and counts in both orders
    - C3c and C3d
    - C4a twice: through Kafka, and as eight concurrent applications in the inbox transaction
    - C4b in both orders, and C4c under each of the C1 to C3b declarations
    - C5a, C5b, C5c (without and with the gap replay), C5e and C6
    - **C5d is not applicable**: Order's effects are business transitions, not a rebuildable projection (ADR-033 section 4).
  - `OrderPublicationTests`:
    - `OrderAwaitingPayment` then `OrderCancelled`, keyed by the merchant, on one partition, in order-version order, with the committed envelope, payload schema and headers, and no customer subject
    - the payment-window expiry publishes `OrderExpired`
    - a failed checkout publishes nothing

**The providers' suites pin the cross-service shapes**, because a service may not reference another service's projects: Cart's `CheckoutHandOffTests`, Catalog's `OrderConsumerContractTests` (5) and Inventory's `OrderConsumerContractTests` (7). Order's in-process stubs implement exactly those shapes.

**Full regression:** see section 11.

## 7. Measurements

The measurements are opt-in (`EC_TEST_MEASURE=true`) and ran once, on 2026-11-28:

- in the SDK container on the developer machine: Docker Desktop on WSL2, with 8 CPUs and 7.7 GiB
- against the Compose SQL Server 2022 and Kafka

**Cart, Catalog and Inventory are simulated** by in-process stubs that answer at once, so the figures show Order's own cost (HTTP pipeline, SQL transactions, tokens, JSON), not a deployment's. They set no target and guarantee nothing. Latencies are in milliseconds.

| Scenario | Concurrency | Operations | Elapsed | Throughput | p50 | p95 | p99 |
|---|---|---|---|---|---|---|---|
| Order detail read (`GET /api/v1/orders/{id}`) | 16 | 800 | 2.01 s | 397.1/s | 38.3 | 49.9 | 75.7 |
| Order history page of 20 (100 orders) | 16 | 800 | 2.18 s | 367.1/s | 41.9 | 60.6 | 81.1 |
| Checkout, 1 line, distinct customers | 16 | 240 | 3.00 s | 80.1/s | 188.7 | 239.9 | 365.9 |
| Checkout, 10 lines, distinct customers | 16 | 240 | 4.80 s | 50.0/s | 239.4 | 417.6 | 588.2 |
| Concurrent checkouts of one cart, 10 rounds (one order each, 150 refused) | 16 | 160 | 5.68 s | 28.2/s | 50.6 | 85.9 | 112.0 |
| Saga recovery of pending checkouts, one worker, sequential | 1 | 200 | 7.09 s | 28.2/s | 30.0 | 55.2 | 65.1 |
| Outbox relay drain to Kafka, one leader | 1 | 5000 | 4.19 s | 1194.4/s | | | |
| Inbox consumer backlog, one instance, 3 partitions (includes host start and group join) | 1 | 2000 | 10.07 s | 198.7/s | | | |

**Reading the figures:**

- **The dependencies' share** of checkout latency, from `order.dependency.duration`, was under 2 % for each of Cart, Catalog and Inventory, because the stubs run in process. Real network calls add their own latency on top. No transaction is open during a remote call, so that latency never extends a lock.
- **Checkout is dominated by its SQL commits:** the order with its saga and claim, then the reservation record, then the cart completion. Each is a short transaction under `UPDLOCK` on its own order.
- **The one-cart race** always produced exactly one order. The other 15 requests were refused with `409` or `422`.
- **The consumer** applies one message per transaction, sequentially per partition. Throughput grows with partitions and instances, never through batching (ADR-023 section 7).

## 8. Deviations from the brief

- **No application containers in Compose:** the repository has none. Only the topic manifest changed.
- **Kafka W3C trace headers are deferred** to the observability phase (ADR-023 section 4). Correlation and causation flow through the envelope, and HTTP trace context flows through `HttpClient`.
- **The service token provider is copied** from Inventory, not extracted: extraction would touch three working services. It stays deferred.
- **C5d is not applicable** to a business-effect consumer (section 6).
- **The cross-service checks** are provider-side contract tests plus stubs, not a run of several services (section 6).
- **The consumer's log templates** name the event `{IntegrationEventId}`, because `{EventId}` collides with the logging framework's own `EventId` property. The older relay templates are unchanged.

## 9. Known limitations and production gates

- **The payment window** is 15 minutes, at most Inventory's `MaxLifetime` (1 hour). No reservation extension exists, so an order expires when its payment window ends.
- **Registering `svc-order` for the deployment** at Identity, and in the allow-lists of Cart (`Cart:Checkout:AllowedClientIds`) and Inventory (`Inventory:Reservations:AllowedClientIds`). Both lists are empty in committed configuration.
- **Production topic settings** for `order.events` and `order.inventory-reservations.dlt`, and mutual TLS for the relay and the consumer.
- **A metrics exporter** (the observability phase): the meters exist, but nothing exports them.
- **A stuck saga** needs an operator ([ORDER_OPERATIONS.md](../operations/ORDER_OPERATIONS.md) section 5). Inventory's own expiry bounds the stock it can hold.
- **The consumer's replay discipline** is an operational procedure ([ORDER_OPERATIONS.md](../operations/ORDER_OPERATIONS.md) section 6): the gap replay after a preference change, and never a replay further back than the record retention.
- **No CI run yet:** the work is ready for push and CI verification.

## 10. Deferred work

- Payment, `Confirmed` with the reservation commit, and the cancellation of confirmed orders (Phase 8, ADR-031 section 10)
- A shared outbound service-token building block
- Kafka trace propagation (observability phase)
- Merchant and administrative order views, fulfillment and notifications
- Tax, shipping, discounts, addresses, and guest and multi-merchant checkout

## 11. Full regression

The final run, on 2026-11-28, covered the whole solution (`dotnet test --solution EnterpriseCommerce.sln -c Release`). It ran in the SDK container with SQL Server 2022, Kafka, MongoDB 8.0, the cache Redis and the session Redis, and with `EC_REQUIRE_INFRA_TESTS=true`.

| Result | Tests |
|---|---|
| Total | 2806 |
| Passed | 2767 |
| Skipped | 37 |
| Failed | 2 |

**The 37 skipped tests:**

- 18 opt-in measurements: Order 7, Inventory 6, Cart 5. Order's ran separately, in section 7.
- 18 BFF browser tests, which need `EC_TEST_BROWSERS=true` and installed browsers.
- the BFF session Redis restart test.

**The 2 failed tests** are the two restart tests that refuse to run without a restartable container: Tenant & Merchant's Kafka outage test and Cart's cache Redis restart test.

**The three restart tests passed in a separate run.** The run used the same build, the Docker socket mounted, Docker's static CLI, and `EC_TEST_KAFKA_RESTART_CONTAINER`, `EC_TEST_REDIS_CACHE_RESTART_CONTAINER` and `EC_TEST_REDIS_RESTART_CONTAINER` set:

- Tenant & Merchant's Kafka outage test
- Cart's cache Redis restart test
- the BFF session Redis restart test

**A load-induced failure.** An earlier full run, with every infrastructure profile loaded on one machine, also failed Tenant & Merchant's `ConcurrentCreation_ForOneAddress_CreatesExactlyOneInvitation` on a lock timeout. Phase 7 does not touch that test. It passed in the final run, and when its project ran alone (218 of 219, the remaining one being the outage test above).

**Other checks:**

- the CI secret-scan expression over the complete test output: no match
- `docker compose --profile <each> config --quiet`: valid for every profile
- the documentation link and anchor check: no broken link

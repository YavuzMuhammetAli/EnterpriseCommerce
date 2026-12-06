# Phase 9: Fulfillment

- **Status:** **implemented and tested locally (2026-12-05)** against SQL Server 2022 and Kafka, including the end-to-end suite of Order, Payment and Fulfillment (section 6). **Not CI-verified until the commits are pushed, and not production-verified** (section 9).
- **Decisions:** [ADR-037](../decisions/ADR-037-fulfillment-service-design.md) (the Fulfillment service), [ADR-038](../decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md) (Order's fulfillment snapshot and the intake), [ADR-039](../decisions/ADR-039-fulfillment-integration-events.md) (events, the consumer `fulfillment.orders`). Owner decisions taken with the plan: Order gets an internal snapshot endpoint and the Kafka contracts stay unchanged; no API container; no merchant cancel.
- **Contracts:** [FULFILLMENT_API_CONTRACT.md](../api/FULFILLMENT_API_CONTRACT.md) and [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md), and the snapshot endpoint added to [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md).
- **Operations:** [FULFILLMENT_OPERATIONS.md](../operations/FULFILLMENT_OPERATIONS.md) (local start, configuration, health, metrics, intake recovery, the dead-letter topic, migrations).

## 1. Scope

**Everything below is delivered** (milestones M1 to M7; M8 is this closure).

| Delivered | Where |
|---|---|
| The Fulfillment service: four layers, its own SQL Server database, the aggregate with immutable lines and a manual shipment, the lifecycle and its append-only history, optimistic concurrency with `If-Match`, the merchant and customer APIs, per-request membership verification | `src/Services/Fulfillment` |
| The intake: a durable table and a lease-based worker that fetches Order's snapshot after `OrderConfirmed`, closure tombstones, closure handling | `src/Services/Fulfillment` |
| Order's internal fulfillment-snapshot endpoint, its policy and allow-list | `src/Services/Order` |
| Events through the shared outbox, and the consumer `fulfillment.orders` through the shared inbox | `src/BuildingBlocks/EnterpriseCommerce.BuildingBlocks.Messaging` |
| Topics, the Gateway route, the development client `svc-fulfillment` and the allow-lists | `deploy`, `src/Gateway` |
| Unit, integration, end-to-end and architecture tests; opt-in measurements | `tests/Fulfillment`, `tests/Order`, `tests/EndToEnd`, `tests/ArchitectureTests` |

**Not in scope** (section 10): shipping addresses, carrier integrations, merchant cancel and the cancellation of a confirmed order, returns, partial shipments, customer notifications, delivery disputes.

**The milestones** (each reviewed before the next starts): M0 design (this document and the three ADRs), M1 foundation, M2 domain and application, M3 persistence, M4 messaging (with Order's endpoint), M5 API, M6 Gateway and deployment, M7 end-to-end tests and measurements, M8 final audit.

## 2. Findings that shaped the design

Read from the accepted ADRs, the contracts and the code before any design decision:

- **`OrderConfirmed` v1 has no lines and no customer subject.** It carries `orderNumber`, `status`, `total`, `paymentId`, `confirmedAtUtc` and `orderVersion`; the envelope adds `tenantId` (the merchant) and `aggregateId` (the order ID). ORDER_EVENTS.md and ADR-023 section 4 keep line contents and the subject out of messages on purpose.
- **Extending the event would break Order's confirmation.** `IntegrationEventSerializer.Options` sets no encoder, so non-ASCII text is escaped as `\uXXXX` (six bytes per UTF-16 code unit). `Serialize` throws when an envelope exceeds `OutboxMessage.EnvelopeMaxBytes` (65,536), and the outbox table has a matching check constraint. An order has up to 50 lines (`CustomerOrder.MaxLines`) with names of up to 200 characters (`ProductSnapshot.MaxNameLength`), so the names alone can reach 60,000 bytes. The event is staged inside Order's confirmation transaction, so an oversized one would make a paid order impossible to confirm. Hence an internal snapshot endpoint (ADR-038 section 2).
- **Order has no internal endpoint** (ADR-031 section 9, ORDER_API_CONTRACT sections 1 and 8). The snapshot endpoint is its first, with its own audience `order-api`, scope `svc.order.fulfillment-snapshots` and an empty-by-default allow-list.
- **Closure events are defensive only.** `CustomerOrder.Cancel` answers `NotCancellable` unless the order is `AwaitingPayment`, `Expire` returns `false` unless it is `AwaitingPayment`, and `Confirmed` has no outgoing transition. `CheckoutFailed` and `PaymentDeclined` emit no event. For one order, `OrderConfirmed` and a closure are mutually exclusive, and `order.events` is keyed by tenant ID, so one order's events stay in commit order. Closure before confirmation and closure after the fulfillment exists are unreachable today. They are implemented and tested (tombstones, the closure table, the intervention flag) because a future cancellation workflow, a dead-letter redrive or a replay can change that.
- **No shipping address exists anywhere in the platform** (ORDER_API_CONTRACT section 9). Phase 9 does not invent one: the lifecycle and the tracking record are real, but a merchant cannot yet learn where to ship (a production gate, section 9).
- **Two user audiences.** Fulfillment is the first service to accept both `ec-merchant` (merchant routes, with membership verification per request, ADR-025) and `ec-storefront` (the customer route). Each route group's policy accepts only its own audience.
- **Reuse.** Payment is the template for the projects, `Program.cs`, the write gate, the design-time factory and the consumer of `order.events`. Inventory provides the permission map, the service-client provider, `InternalApiCaller` and the problem helpers. Catalog's `EntityTags` provides `If-Match`. The building block already runs several inbox consumers per service (ADR-036 section 4).
- **Next numbers.** The next ADR is 037 (the highest is ADR-036). The next development ports are 7108 and 5108 (Payment holds 7107). `LoggerMessage` event IDs 8000 to 8199 are unused by any service.
- **Deployment convention.** Compose holds infrastructure only, and the repository has no Dockerfile. Services run with `dotnet run`.

## 3. The fulfillment lifecycle

```mermaid
stateDiagram-v2
    [*] --> Pending: intake (OrderConfirmed + Order snapshot)
    Pending --> Preparing: merchant starts preparation
    Preparing --> Packed: merchant marks packed
    Packed --> Packed: register / amend shipment, tracking
    Packed --> Shipped: dispatch (shipment registered)
    Shipped --> Shipped: update tracking
    Shipped --> Delivered: merchant confirms delivery
    Pending --> Cancelled: order closed
    Preparing --> Cancelled: order closed
    Packed --> Cancelled: order closed
    Shipped --> Shipped: order closed, intervention flagged
    Delivered --> Delivered: order closed, intervention flagged
    Delivered --> [*]
    Cancelled --> [*]
```

The table in `Fulfillment.Domain` is the only source, and every pair is unit-tested. The rules (ADR-037 section 3):

- a repeated transition whose target already holds is an idempotent no-op: no history row, no version increase, no event;
- every other transition from a disallowed state is `InvalidTransition`;
- `Delivered` and `Cancelled` never reopen;
- a closure after dispatch never changes the status. It flags the fulfillment for a person;
- there is no merchant cancel endpoint: a paid order needs the refund workflow (ADR-013 rule 6).

## 4. The flow

```mermaid
sequenceDiagram
    participant O as Order
    participant K as Kafka (order.events)
    participant F as Fulfillment
    participant M as Merchant
    participant C as Customer
    participant T as Tenant & Merchant
    O->>K: OrderConfirmed (outbox relay)
    K-->>F: fulfillment.orders consumer (inbox)
    F->>F: OrderIntake AwaitingSnapshot (with the processed-event record)
    F->>O: GET /internal/v1/orders/{id}/fulfillment-snapshot (svc-fulfillment)
    O-->>F: 200 lines, customerSubject, tenantId
    F->>F: one transaction: Fulfillment Pending + history + FulfillmentCreated (outbox) + intake Fulfilled
    F-->>K: FulfillmentCreated (relay)
    M->>F: GET fulfillments (membership verified at T&M on every request)
    F->>T: verify membership (svc-fulfillment)
    T-->>F: verdict and role
    M->>F: POST preparation, POST packing (If-Match)
    M->>F: PUT shipment (carrier, tracking), POST dispatch
    F-->>K: ShipmentDispatched
    M->>F: POST delivery (Owner or Admin)
    F-->>K: FulfillmentDelivered
    C->>F: GET /api/v1/fulfillment/orders/{orderId} (storefront token)
```

The other paths (ADR-038 and ADR-039):

| Situation | Effect |
|---|---|
| Order is unreachable when the intake runs | The intake stays `AwaitingSnapshot`, retried forever with a backoff capped at 5 minutes. `/health/intake` degrades. |
| `OrderConfirmed` is redelivered | The inbox deduplicates it. A second intake or fulfillment is impossible (primary key and unique `OrderId`). |
| Order answers `404` or `409`, or the snapshot's tenant or order disagree | The intake is `Rejected`, with an error log and a metric. An operator requeues it. |
| A closure arrives before the confirmation (unreachable today) | A `Closed` tombstone is recorded, and the later `OrderConfirmed` is a no-op. |
| A closure arrives while a worker holds a snapshot (unreachable today) | The worker's final re-lock finds the intake `Closed` and discards the snapshot. |
| A closure arrives after creation, before dispatch (unreachable today) | `Cancelled` and `FulfillmentCancelled`. |
| A closure arrives after dispatch (unreachable today) | The status does not change. `InterventionRequired` is set, with a history row, a metric and a Warning. |
| Two merchants act on one fulfillment at once | One wins. The other answers `200` if its target holds, otherwise `412`. |
| A client repeats a command after a lost answer | `200` with the current representation, even with a stale tag. |
| Kafka is down | No fulfillment is created. Order, Payment and Inventory are unaffected, and the topic's retention bounds the outage a consumer can recover from without a backfill. |

## 5. Implementation notes

The service follows the layout of Order and Payment (Domain, Application, Infrastructure, Api; no mediator), and was built in milestones, each committed on its own:

- **M1, foundation:** the projects, hosting, the two JWT schemes (`merchant`, audience `ec-merchant`; `customer`, audience `ec-storefront`), the messaging tables and the architecture rules.
- **M2, domain and application:** the aggregate and its transition table (`Pending`, `Preparing`, `Packed`, `Shipped`, `Delivered`, `Cancelled`), the shipment draft and its validation, the order intake with its closure tombstone, the permission table by merchant role, and the command and query use cases.
- **M3, persistence:** EF Core on SQL Server with the write gate (the row lock, the retry, the staged outbox rows), the history table with its append-only triggers, the migrations, and the queries.
- **M4, messaging:** the inbox consumer `fulfillment.orders` on Order's events, the intake worker (leased claims on SQL Server's clock) with its Order snapshot client, the outbox relay publishing `FulfillmentCreated`, `ShipmentDispatched`, `FulfillmentDelivered` and `FulfillmentCancelled` to `fulfillment.events`, the committed schemas and samples, and the requeue runbook. Order gained the internal snapshot endpoint (ADR-038 section 1).
- **M5, API and authorization:** the merchant endpoints under `/api/v1/fulfillment/tenants/{tenantId}/fulfillments` and the customer view `/api/v1/fulfillment/orders/{orderId}`. Membership is verified at Tenant & Merchant on every request, never cached, and fails closed with `503`. `If-Match` preconditions, the problem types of the contract, request limits and `no-store`.
- **M6, Gateway and deployment:** the `fulfillment-api` route (nothing under `/internal` is routed), the `svc-fulfillment` client and the allow-list entries in the development key tool, and the local-start documentation.
- **M7, end to end, reliability and measurements:** the checkout end-to-end project gained Fulfillment as a third host; the opt-in measurements (section 7).

**Choices worth knowing** (the decisions themselves are in ADR-037 to ADR-039):

- A fulfillment is created by Fulfillment itself, not by the event: the consumer only records an intake, and a worker reads Order's snapshot over HTTP. The event does not carry what is needed, and a lost or late snapshot only delays the intake.
- Every write takes the row lock first, then decides: a repeat answers `200`, then a stale tag `412`, then legality `409` (API contract section 2).
- The customer view is a separate representation: no note, no product or variant IDs, no actor, no intervention flag, and the shipment appears only once dispatched.
- Dispatch is never undone by a later closure: a closure of a shipped order sets the intervention flag and publishes nothing (ADR-039).

## 6. Test evidence

Evidence so far (milestones M1 to M7). Every suite ran in the `mcr.microsoft.com/dotnet/sdk:10.0.301` container on the Compose network (Windows Smart App Control blocks freshly built test DLLs on the host), against the Compose SQL Server 2022 and Kafka, with `EC_REQUIRE_INFRA_TESTS=true`; the Fulfillment integration run also had the broker restart variables, so its real Kafka outage test ran. **Not CI-verified, and the full solution run of the final audit is still to be done.**

| Suite | Passed | Failed | Skipped |
|---|---|---|---|
| `Fulfillment.UnitTests` | 383 | 0 | 0 |
| `Fulfillment.IntegrationTests` | 197 | 0 | 6 (opt-in measurements) |
| `Checkout.EndToEndTests` (Order, Payment and Fulfillment) | 18 | 0 | 1 (opt-in measurement) |
| `ArchitectureTests` | 490 | 0 | 0 |
| `Order.UnitTests` | 193 | 0 | 0 |
| `Order.IntegrationTests` | 165 | 0 | 7 (opt-in measurements) |
| `Payment.UnitTests` | 152 | 0 | 0 |
| `Payment.IntegrationTests` | 75 | 0 | 8 (opt-in measurements) |
| `Gateway.IntegrationTests` | 148 | 0 | 0 |

**What is covered** (with persisted state, not only HTTP answers):

- **Domain and application:** every pair of the transition table; the shipment rules; the closure rules (before dispatch, after dispatch); the permission table by role; the intake state machine and its backoff.
- **Persistence:** the write gate and its retry, the row lock under concurrent writers, the append-only history, the migrations and their checks, the queries and their paging.
- **Messaging:** the consumer (duplicate, replay, unsupported version, poison message to the dead-letter topic), the intake worker (leases, restarts, unavailable Order, a contract break), the relay (ordering, restart, a real broker outage), and every event against the committed schemas.
- **API (`FulfillmentApiTests`, 80+ cases):** both route groups with real RS256 tokens (wrong audience, expired, unknown key, wrong issuer, wrong `typ`, a service token), the role matrix over all nine merchant endpoints, cross-tenant access, the customer view and what it hides, `If-Match` (missing, malformed, weak, wildcard, stale, a repeat with a stale strong tag), `409` with its extensions, validation and size limits (a real Kestrel test for `413`), eight failure modes of the membership verifier (always `503`, nothing written, never cached), and the whole HTTP lifecycle with its history and outbox events.
- **End to end (`FulfillmentScenarioTests`):** a real checkout and payment to `Confirmed`, then one fulfillment from the real intake and Order's real snapshot endpoint and policy with a real service token; the merchant list, detail, preparation, packing, shipment, dispatch and delivery (Staff gets `403` on the delivery); the customer's tracking and history; another tenant and another customer get `404`; failed requests persist nothing; a cancelled, a declined and an expired order create no fulfillment (checked after the consumer caught up past those facts); a duplicate delivery of the confirmation creates one fulfillment and one event; a closure of a dispatched order leaves it `Shipped` with the intervention flag and publishes no `FulfillmentCancelled`; the three events arrive on the topic keyed by the tenant, in order, valid against the schemas; a missing verdict from Tenant & Merchant answers `503` and writes nothing; and the reliability scenario below.
- **Reliability scenario:** the intake worker and then the consumer are stopped (a deployment), orders are confirmed meanwhile, and a restarted host catches up: the recorded intake completes, and the confirmation that was never consumed is read and fulfilled, each exactly once.
- **Gateway and architecture:** the `fulfillment-api` route and the absence of any internal route; the layer rules for the new projects.

**Defects found while writing the suites:** one, a test-only isolation problem of Order's consumer tests, in section 8. No Fulfillment defect was found by the end-to-end suite.

## 7. Measurements

Opt-in (`EC_TEST_MEASURE=true`), never in CI (`tests/Fulfillment/EnterpriseCommerce.Fulfillment.IntegrationTests/Measurements/FulfillmentMeasurements.cs`). **One developer machine, the one of Phase 8:** Intel Core i5-10300H (4 cores, 8 threads); the Docker Desktop VM (WSL2) with 8 CPUs and 7.7 GiB; SQL Server 2022 CU28 and Kafka 4.4.0 (one broker, KRaft) in Compose; the .NET 10.0.301 SDK container on the Compose network; the in-memory test server with real RS256 tokens. **Tenant & Merchant and Order are stubs over in-process HTTP** (instant answers), so the figures show Fulfillment's own cost on this machine (HTTP pipeline, token validation, the membership call, SQL transactions, row locks, JSON); they promise nothing about production throughput. One run, nothing excluded; each scenario starts from the state its own setup creates in a shared throwaway database.

| Scenario | Concurrency | Operations | Elapsed | Throughput | p50 ms | p95 ms | p99 ms | Outcome classes (HTTP status: count) |
|---|---|---|---|---|---|---|---|---|
| `OrderConfirmed` applied to the fulfillment visible (sequential; the hosted worker polls every 100 ms, so the floor is about 50 ms) | 1 | 40 | 5.05 s | 7.9/s | 111.0 | 212.2 | 213.4 | - |
| merchant list, 200 fulfillments, pages of 20 (token and membership call included) | 16 | 400 | 1.28 s | 313.5/s | 22.7 | 45.8 | 75.1 | 200: 400 |
| merchant detail with lines and shipment | 16 | 400 | 0.40 s | 1001.2/s | 14.7 | 25.6 | 29.5 | 200: 400 |
| transition: start preparation, each caller on its own fulfillments | 16 | 144 | 1.27 s | 113.2/s | 48.8 | 71.8 | 79.0 | 200: 144 |
| dispatch (packed, shipment registered; writes a history row and an outbox row) | 5 | 15 | 0.11 s | 135.2/s | 20.5 | 59.3 | 59.3 | 200: 15 |
| 16 concurrent identical start-preparation requests per fulfillment, 19 fulfillments (one history row each, asserted) | 16 | 304 | 1.46 s | 208.6/s | 26.3 | 139.6 | 163.6 | 200: 304 |
| `OrderConfirmed` through the inbox, first delivery (record and intake) | 1 | 100 | 1.81 s | 55.3/s | 8.2 | 12.5 | 72.7 | - |
| the same `OrderConfirmed` delivered again (the processed-event record answers) | 1 | 100 | 0.38 s | 261.3/s | 3.4 | 4.8 | 12.0 | - |
| inbox consumer applies a backlog of `OrderConfirmed`, 3 partitions (includes host start and group join) | 1 | 300 | 2.79 s | 107.4/s | - | - | - | - |
| intake worker has created the fulfillments from that backlog (stub Order, parallelism 4; cumulative, includes the consumer phase) | 4 | 300 | 2.90 s | 103.4/s | - | - | - | - |
| outbox relay has published the `FulfillmentCreated` events (cumulative, includes everything before it) | 1 | 300 | 3.01 s | 99.8/s | - | - | - | - |

**Reading them:**

- No request failed, timed out or was rejected: the outcome classes would show it, because nothing is filtered. In the concurrent row all 304 answers were `200`: one request transitions, and the others are repeats of a state that already holds (API contract section 2), so no `412` or `409` appears and no `concurrency-conflict` was needed. The row lock serializes the 16 writers of one fulfillment; the p95 of 139.6 ms is their wait.
- The detail read is the cheapest path (no write, one query); the list pays for the count and the page. Both include one token validation and one membership call to the stub.
- A transition runs one transaction under the row lock (lock, load, decide, history row, outbox row on dispatch and creation); this scenario has 16 callers on different rows, so it shows no lock waits (the next one does).
- The first delivery of `OrderConfirmed` writes the processed-event record and the intake; a duplicate costs one lookup, about a third of the time at p50.
- The intake-to-fulfillment latency is bounded below by the worker's poll interval (100 ms here); the measured p50 of 111 ms is that interval plus the intake (an HTTP call to the stub Order and one transaction), which this run does not separate.
- **Bottlenecks:** the per-fulfillment row lock serializes one fulfillment's writes by design; the relay publishes sequentially from one leader per service (ADR-023); the consumer and the worker share the database with the API.

## 8. Deviations from the prompt

These are differences between the Phase 9 prompt and the approved plan, decided by the owner or forced by the repository's conventions:

- **No Compose API container.** Compose holds infrastructure only and the repository has no Dockerfile, so Fulfillment follows the convention: `dotnet run` on 7108 and 5108, its own `FulfillmentDatabase` on the shared `sqlserver` container, and its topics in `kafka/topics.txt`. This is an owner decision.
- **The phase document is `docs/architecture/PHASE_9_FULFILLMENT.md`,** not `docs/PHASE_9_FULFILLMENT.md`. Every phase document lives in `docs/architecture/PHASE_*.md`, so the repository convention wins.
- **No merchant cancel.** Cancelling a paid, confirmed order needs the refund workflow of Order and Payment, which ADR-013 rule 6 keeps as a separate, undesigned workflow. A fulfillment cancelled alone would strand a charged order. The only cancellation is the defensive reaction to Order's closure events. This is an owner decision.
- **Order's events are unchanged.** `OrderConfirmed` does not carry what Fulfillment needs, and it cannot safely (section 2), so Order gains an internal snapshot endpoint instead (an owner decision, ADR-038).
- **Parallel test modules race with the broker-restart tests (pre-existing, widened by Phase 9, fixed in CI).** Inventory and Tenant & Merchant already had a test that stops and starts the shared Kafka container; Fulfillment added a third. With `EC_TEST_KAFKA_RESTART_CONTAINER` set (as CI does) and modules in parallel, two full runs of the Phase 9 tree failed in different places: run 1 `CheckoutPaymentScenarioTests.S12_...` (order not Confirmed within 60 s; the project passes alone, 18 passed), run 2 `PaymentKafkaTests.MalformedAndUnsupportedMessages_...` ("Unable to replicate the partition: All brokers down") and a Bff test (below). The same tree with `--max-parallel-test-modules 1` passed: 3811 passed, 0 failed, 51 skipped. CI now runs the solution with that flag; the test code is unchanged.
- **One Bff failure in the same parallel run, not reproduced.** `SigningKeyRotationTests.AfterAnEmergencyRotation_TheFirstLoginFails_AndTheRefreshedJwksAcceptsTheNext` failed once (`Assert.True` after the key replacement, 3.5 s; no timeout in the log). It passed in each of 3 runs of the Bff integration project alone and in both serial full runs. The log carries no contention signature, so its cause is unconfirmed; it is recorded as an intermittent failure that occurred under a parallel, broker-restarting run. (Those three project runs also showed `SessionStoreRestartTests.Sessions_SurviveASessionRedisRestart` failing, only because that run had no docker CLI for the restart; it passes in the full runs that have it.)
- **A pre-existing, intermittent Order test failure, found during Phase 9, explained and fixed in the test harness** (commit `test(order): isolate each consumer test from outbox rows an earlier test left pending`). `Order.IntegrationTests` `ReservationExpiredConsumerTests.ADuplicateDelivery_IsAppliedOnce_AndPublishesOneOrderExpired` sometimes failed in a full run of the project with `Topic test.order.duplicate.events.<guid>: the expected messages did not arrive within 00:01:00; read 0`.
  - **Not caused by Phase 9:** it failed at `70141e0`, the baseline before Phase 9 (1 failure in 8 full runs), at `45c1616` (1 in 2) and at the Phase 9 tree (3 in about 10). Alone, the test passed 6 of 6.
  - **Cause, from the captured log of a failing run:** the relay was the leader, so leadership was not the problem. It was halted at an `OrderExpired` row that an earlier test of the class had left pending: publishing it timed out (`Local_MsgTimedOut`, 18 attempts over 3 minutes, across many test hosts), apparently while the broker was slow under load (all failing runs overlapped other heavy work on the same machine). The consumer tests of a class share one database, the relay publishes strictly in order and halts at a row it cannot publish (ADR-023, as designed), and the retry state is kept on the row. So one slow publish cascaded into every later test of the class, and the test that reads its own events topic failed.
  - **Fix, test-only:** `ConsumerHarness.CreateAsync` discards the pending outbox rows before it starts a test's host. Tests of one class run one after another, so nothing live is lost. The relay's behavior is unchanged, and no production code was touched.
  - **Evidence:** 4 consecutive full runs of the project, passed, while the Fulfillment and Payment integration suites and the checkout end-to-end suite ran concurrently on the same machine and broker (the condition that produced the failure). Before the fix, a run under such load failed. This shows the fix works under load; it is not a proof that no other timing sensitivity exists.
- **MCR withdrew the pinned SQL Server image tag (found by the first CI run of the Phase 9 push, fixed by re-pinning).** The `sqlserver` service container of CI failed at `docker pull mcr.microsoft.com/mssql/server:2022-CU28-ubuntu-22.04` with `not found`: the tag list of `mcr.microsoft.com/v2/mssql/server/tags/list` no longer holds any `2022-CU28` tag, and the tag had survived only in the local Docker cache. `ci.yml` (both jobs), `deploy/docker/compose.yaml` and `deploy/docker/README.md` now pin `2022-CU27-GDR2-ubuntu-22.04`, the newest SQL Server 2022 Ubuntu 22.04 tag available. It is still a pinned tag, never `latest`. The Phase 1 to 6 documents keep `CU28` because they record what was used at the time.

## 9. Production readiness gates

| Gate | Why |
|---|---|
| A shipping address model (collected at checkout or held by a customer profile), carried by the snapshot to the fulfillment, with privacy review and retention | Merchants cannot ship without an address, and none exists |
| A carrier adapter behind a port, with its own idempotency, verified callbacks if offered, and a review of what the tracking reference exposes | Only `Manual` exists, and a tracking reference is not proof of delivery |
| The workflow that cancels or refunds a confirmed order (ADR-013 rule 6), and the handling of a closure after dispatch | A paid order cannot be cancelled today, and the intervention flag only warns |
| Retention of fulfillments, lines, shipments, history and intakes | Nothing is deleted in Phase 9, and the lines and the customer subject are personal data |
| Retention of closure tombstones, bounded below by the longest replay window (`order.events` 7 days, `fulfillment.orders.dlt` 14 days, plus a redrive margin) | A tombstone is written for every unconfirmed order that closes (every cancelled or expired checkout), so tombstones outnumber fulfillments. Deleting one earlier could let a replayed `OrderConfirmed` create a fulfillment for a closed order. Not implemented in Phase 9. |
| A decision on a user-visible actor in the history | Actor subjects stay in the database, and a merchant cannot yet see who dispatched |
| A building-block extraction of the service-token provider | Fulfillment's is the fourth copy of Inventory's |
| Kafka production configuration (partitions, replication, mutual TLS) for `fulfillment.events` and `fulfillment.orders.dlt` | Local values only |
| Alerts on the pending intakes' oldest age, rejected intakes, intervention-flagged fulfillments, the relay backlog and the consumer's dead letters | No exporter is wired yet (observability phase) |
| An operated allow-list for `svc-fulfillment` at Order and at Tenant & Merchant | Both are empty in committed configuration |
| Customer notifications on the events | Notification is a later phase |
| CI verification of every suite, including the end-to-end project | Pending the owner's push |

## 10. Deferred

- Shipping addresses and anything that depends on them (labels, rates, address validation)
- Carrier integrations, tracking synchronization, delivery proof
- Cancellation and refund of a confirmed order, merchant cancel, returns
- Partial shipments, split packages, several shipments per order
- Customer-confirmed delivery, delivery disputes, a delivery timer
- Notification on the fulfillment events (with Notification)
- Merchant-visible history actors, and an administrative view across tenants
- Kafka trace headers (observability phase)

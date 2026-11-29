# Phase 8: Payment

- **Status:** implemented and tested locally (2026-11-29) against SQL Server 2022 and Kafka 4.4, including an end-to-end suite of Order and Payment. **Not CI-verified until the commits are pushed and the pipeline runs**, and not production-verified: a real payment provider adapter is a production gate (section 9).
- **Decisions:** [ADR-034](../decisions/ADR-034-payment-service-design.md) (the Payment service), [ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md) (checkout payment and confirmation in Order), [ADR-036](../decisions/ADR-036-payment-events-and-multiple-inbox-consumers.md) (events, `OrderConfirmed`, several inbox consumers per service). Owner decisions taken with the plan: **charge and refund** (not authorize, capture and void), and **cancellation while a payment is in flight** is allowed, with a refund if the charge succeeds.
- **Contracts:** [PAYMENT_API_CONTRACT.md](../api/PAYMENT_API_CONTRACT.md), [PAYMENT_EVENTS.md](../events/PAYMENT_EVENTS.md), and the Phase 8 additions to [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md) (section 6a) and [ORDER_EVENTS.md](../events/ORDER_EVENTS.md).
- **Operations:** [PAYMENT_OPERATIONS.md](../operations/PAYMENT_OPERATIONS.md), and the Phase 8 additions to [ORDER_OPERATIONS.md](../operations/ORDER_OPERATIONS.md).

## 1. Scope

| Delivered | Where |
|---|---|
| The Payment service: four layers, its own SQL Server database, a provider port, a deterministic and durable simulated provider, the payment state machine, idempotency, leases, reconciliation, refunds, an operator requeue | `src/Services/Payment` |
| Checkout completion in Order: the payment request, three saga states, the Inventory commit, `Confirmed`, `PaymentDeclined`, cancellation during payment | `src/Services/Order` |
| Events both ways through the shared outbox and inbox; the block runs several consumers per service | `src/BuildingBlocks/EnterpriseCommerce.BuildingBlocks.Messaging` |
| Topics, the Gateway route, the development client and allow-list | `deploy`, `src/Gateway` |
| Unit, integration, end-to-end and architecture tests; opt-in measurements | `tests/Payment`, `tests/Order`, `tests/EndToEnd`, `tests/ArchitectureTests` |

**Not in scope** (section 10): a real provider, authorization and void, customer-requested refunds of confirmed orders, partial refunds, refund events, a second payment attempt after a decline.

## 2. Findings that shaped the design

Read from the accepted ADRs and the code before any change:

- **Order's saga** (ADR-031): durable state in `CheckoutSagas` with leases claimed by `UPDATE TOP ... WITH (UPDLOCK, READPAST)`, a deadline at the reservation's `expiresAt` + 30 s, idempotent remote calls with persisted requests, `Stuck` and an SQL requeue. It is extended, not duplicated: Payment's worker reuses the same lease technique.
- **Inventory** (ADR-026): commit and release are idempotent transitions; `409 reservation-expired` and `-released` are definitive; **a committed reservation cannot be reversed, and no reservation can be extended.** Hence **charge first, then commit**, and a **refund** as the only compensation of a success that cannot be used.
- **Reservation expiry:** Inventory expires reservations itself at `expiresAt` (15 minutes by default). Order cannot hold stock longer, so `payBy` = `paymentDueAt` − 2 minutes leaves time for the result and the commit, and a later success is refunded.
- **The inbox block** registered one consumer per service; Order needed a second. It now registers one per profile (ADR-036 section 4).
- **Service clients:** `svc-order` already obtains one `private_key_jwt` token per scope; it gains `svc.payment.payments`. Payment calls no service and needs no client of its own.

## 3. The payment lifecycle

```mermaid
stateDiagram-v2
    [*] --> Initiated
    Initiated --> Processing: provider accepted, result pending
    Initiated --> Unresolved: timeout, unavailable, lost answer
    Initiated --> Succeeded
    Initiated --> Failed: declined / payBy passed / order closed
    Processing --> Succeeded
    Processing --> Failed: declined
    Unresolved --> Processing
    Unresolved --> Succeeded
    Unresolved --> Failed: declined / not found after payBy and settle time
    Succeeded --> RefundPending: order closed
    RefundPending --> Refunded
    Processing --> RequiresIntervention
    Unresolved --> RequiresIntervention
    RefundPending --> RequiresIntervention
    Initiated --> RequiresIntervention: contradicting answer
    RequiresIntervention --> Processing: operator requeue
    RequiresIntervention --> Unresolved: operator requeue
    RequiresIntervention --> RefundPending: operator requeue
    Failed --> [*]
    Refunded --> [*]
```

The table in `Payment.Domain` (`PaymentTransitions`) is the only source; every pair is unit-tested. The rules that protect money are in ADR-034 section 5; the most important:

- a send is recorded before the call, so a crash after it is reconciled by query, never resent blindly;
- a timeout or `Unavailable` is never a failure;
- nothing is sent at or after `payBy`, nor for a closed order;
- a charge fails only on a decline, or when it is not found past `payBy` and the settle time;
- a success whose order closed becomes `RefundPending` at once, whichever fact arrived first;
- one refund attempt at a time, a new key per attempt, and never `Refunded` without the provider's success.

## 4. The checkout flow

```mermaid
sequenceDiagram
    participant C as Customer
    participant O as Order
    participant P as Payment
    participant S as Simulator ledger
    participant I as Inventory
    participant K as Kafka
    C->>O: POST /api/v1/orders/{id}/payment (sim token)
    O->>O: record request, saga RequestingPayment
    O->>P: POST /internal/v1/payments (svc-order, key order-{id}, order's total, payBy)
    P->>P: Initiated + charge operation (one transaction)
    P->>P: mark the send
    P->>S: Charge(charge-{paymentId})
    S-->>P: Succeeded / Declined / Pending / Unknown / Unavailable
    P->>P: apply the answer (+ outbox row)
    P-->>O: 201 {paymentId}
    O->>O: saga AwaitingPaymentResult (deadline timer)
    P-->>K: PaymentSucceeded (relay)
    K-->>O: order.payments consumer (inbox)
    O->>O: matching payment and total: saga CommittingReservation
    O->>I: commit reservation
    I-->>O: 200 Committed
    O->>O: Confirmed + OrderConfirmed (outbox)
    O-->>K: OrderConfirmed
    K-->>P: payment.orders consumer: OrderOutcome = Confirmed
```

The other paths (ADR-035 sections 3 to 7):

| Situation | Order | Payment |
|---|---|---|
| Declined | `CheckoutFailed` (`PaymentDeclined`), stock released | `Failed` (`Declined`) |
| Timeout, then a success or a decline | waits for the event | `Unresolved`, reconciled by query, then the result |
| No result by the deadline | `Expired` (`PaymentWindowElapsed`), stock released, `OrderExpired` | stops sending at `payBy`; a later success is refunded on `OrderExpired` |
| Success, but the commit finds the reservation expired | `Expired` (`ReservationExpired`), `OrderExpired` | refunds on `OrderExpired` |
| Customer cancels while the payment is in flight | `Cancelled`, stock released, `OrderCancelled` | a never-sent charge fails (`OrderClosed`); a success is refunded |
| Closure before the payment exists | | records an `OrderClosures` row; a later create answers `409 order-closed` |
| Duplicate or replayed events | inbox dedup + idempotent transitions | inbox dedup + idempotent transitions |

## 5. Implementation notes

- **Payment** (`EnterpriseCommerce.Payment.*`): `OrderPayment` (the aggregate; `Payment` would clash with the namespace), `ProviderOperation`, `PaymentTransitionRecord`, `OrderClosure`; `CreatePaymentHandler`, `PaymentStepRunner`, `OrderFacts`; `PaymentDbContext`, `PaymentWriteGate` (the create path and the closure path lock the order's key range of `Payments` with `UPDLOCK, HOLDLOCK`), `PaymentWorker`, `SimulatedPaymentProvider`, the handlers of `payment.orders`.
- **Order:** `OrderPaymentRequest` (table `OrderPayments`), `CheckoutSaga.RequestPayment`, `ApplyPaymentCreateOutcome`, `ApplyPaymentSucceeded`, `ApplyPaymentFailed`, `ApplyCommitOutcome`; `RequestPaymentHandler`; `PaymentClient`; `InventoryReservationClient.CommitAsync`; `PaymentSucceededHandler` and `PaymentFailedHandler`; migration `PaymentAndConfirmation`.
- **Messaging block:** `AddSqlServerInboxConsumer` keyed by the profile's settings section, `AddInboxEventHandler`, `ConsumerHealthCheck`; Order's existing consumer is unchanged in behaviour.
- **Migrations:** `InitialPaymentSchema` (Payment, including the append-only trigger and the `simulator` schema) and `PaymentAndConfirmation` (Order). Both `Down`s refuse while money facts exist.
- **Gateway:** `payment-api` routes `/api/v1/payments/**` to 7107 in Development; `/internal/**` stays unrouted.
- **No new technology, framework or package category.** No Dockerfile: the repository runs services with `dotnet run`, and Compose holds infrastructure only.

## 6. Test evidence

Every suite ran in the `mcr.microsoft.com/dotnet/sdk:10.0.301` container on the Compose network (Windows Smart App Control blocks freshly built test DLLs on the host), against the Compose SQL Server 2022 (CU28) and Kafka 4.4.0, with `EC_REQUIRE_INFRA_TESTS=true`.

| Suite | Passed | Failed | Skipped |
|---|---|---|---|
| `Payment.UnitTests` | 152 | 0 | 0 |
| `Payment.IntegrationTests` | 75 | 0 | 8 (opt-in measurements) |
| `Checkout.EndToEndTests` | 12 | 0 | 1 (opt-in measurement) |
| `Order.UnitTests` | 191 | 0 | 0 |
| `Order.IntegrationTests` | 146 | 0 | 7 (opt-in measurements) |
| `BuildingBlocks.Messaging.UnitTests` | 77 | 0 | 0 |
| `ArchitectureTests` | 434 | 0 | 0 |
| `Gateway.IntegrationTests` | 143 | 0 | 0 |
| **The full solution run** | see section 6.1 | | |

**What is covered** (all with persisted state, not only HTTP answers):

- **Domain:** every pair of the transition table; every path of the aggregate (send, decline, pending, timeout, unavailable, not-found before and after `payBy` and the settle time, lost answers, closures in every status, refunds with lost answers and failures, the bounded reconciliation, contract violations, the requeue, duplicate answers); money and reference validation; Order's saga decisions for payment, commit, deadline, cancellation and late facts.
- **SQL Server:** migrations up and down, the append-only trigger, the check constraints as backstops, unique keys; 20 concurrent duplicates of one key (one payment, one charge), 10 concurrent keys for one order (one winner), 15 rounds of the create-closure race, disjoint claims by two workers, a runner without the lease changing nothing, a crash after the send reconciled without a second charge, a host restart.
- **Kafka:** the relay's publication with correlation and key; the consumer applying a closure delivered three times once; dead-lettering of a schema-invalid payload; unsupported versions and types acknowledged without a record; Order's existing consumer acceptance tests C1 to C6 unchanged.
- **Order outcomes at Payment** (`OrderOutcomeTests`, and one Kafka test of the real consumer): `OrderConfirmed` keeps a success `Succeeded` with no refund operation, ledger entry or due work, also when duplicated or redelivered; `OrderCancelled` and `OrderExpired` after a success start exactly one refund each; a stale closure of either kind after the confirmation is recorded with no effect. The first applied order outcome is final (`OrderPayment.RecordOrderClosed` and `RecordOrderConfirmed` apply only while `OrderOutcome` is `Pending`); a mutation that let a closure override a confirmation failed five of these tests. These tests were added after the three full runs of section 6.1, and the Payment, end-to-end and architecture suites were rerun with them.
- **End to end, the 16 required scenarios** in 12 tests: success and confirmation; decline; timeout then success; timeout then decline; duplicate and concurrent payment requests; duplicate provider success and replayed events; success after expiry (refunded); refund success; refund failure and retry; reservation expiry during payment; cancellation during payment; Payment restart during an active payment; concurrent attempts for one order; an out-of-order event; duplicate and replayed Kafka events; recovery of a payment stopped for an operator by the runbook requeue.

### 6.1 Full regression

`dotnet test --solution EnterpriseCommerce.sln -c Release` ran three times in the container, against the Compose SQL Server 2022, Kafka, MongoDB and both Redis instances. Nothing was excluded.

| Run | Total | Passed | Failed | Skipped | Failures and their causes |
|---|---|---|---|---|---|
| 1 | 3175 | 3125 | 5 | 45 | Catalog (2) and Cart (1) request-size tests: the SDK image sets `ASPNETCORE_HTTP_PORTS=8080`, which overrides their own Kestrel port; the variable is now unset in the container. `Checkout.EndToEndTests` S05: a repeated payment request answered `409` once the order had moved on; fixed in `CustomerOrder.RequestPayment` (an existing request is answered before the status check), with a unit test. `Payment.IntegrationTests`: a timing test (below). |
| 2 | 3176 | 3130 | 1 | 45 | `CreatePaymentTests.AProviderThatNeverAccepts_FailsOnlyAfterTheDeadlineAndTheSettleTime`: under full-suite load the create needed more than its 10-second window before its transaction, and Payment correctly refused it as `409 payment-window-elapsed`. The window is now 30 seconds; every assertion is unchanged. |
| 3 | 3176 | 3128 | 0 | 48 | None. |

**Skips.** Run 3 skipped 22 opt-in measurements, 5 Cart measurements and 18 browser tests (`EC_TEST_BROWSERS`), as runs 1 and 2 did, and also three restart tests whose container variables it did not set: Tenant & Merchant's Kafka outage, Cart's cache Redis restart and the BFF's session Redis restart. Those three suites were then rerun with the variables and `EC_REQUIRE_INFRA_TESTS=true`: Tenant & Merchant 219 of 219, Cart 127 passed with only its 5 measurements skipped, the BFF 63 of 63. In run 2 the same restart tests had passed within the full run.

**Not run:** the 18 browser tests (they need `EC_TEST_BROWSERS=true` and a browser in the container) and GitHub Actions CI, which is pending until the commits are pushed.

## 7. Measurements

Opt-in (`EC_TEST_MEASURE=true`), never in CI. **One developer machine:** Intel Core i5-10300H (4 cores, 8 threads); the Docker Desktop VM (WSL2) with 8 CPUs and 7.7 GiB; SQL Server 2022 CU28 and Kafka 4.4.0 (one broker, KRaft) in Compose; the .NET 10.0.301 SDK container on the Compose network; the in-memory test server. The provider is the simulator, whose ledger is in the same database. **These figures show Payment's own cost on this machine; they promise nothing about production throughput.** Each `create` row starts from an empty database of its own test.

| Scenario | Concurrency | Operations | Elapsed | Throughput | p50 ms | p95 ms | p99 ms | Outcome classes |
|---|---|---|---|---|---|---|---|---|
| create (`sim-approve`), inline first attempt | 16 | 320 | 4.54 s | 70.5/s | 205.0 | 325.0 | 458.7 | succeeded 320 |
| create (`sim-decline`), inline first attempt | 16 | 320 | 5.07 s | 63.1/s | 231.4 | 349.8 | 399.9 | declined 320 |
| create (`sim-timeout-approve`), inline first attempt | 16 | 320 | 11.15 s | 28.7/s | 234.3 | 344.1 | 398.4 | processing or unresolved 320 |
| 20 concurrent duplicates of one key, 10 orders (one charge each, asserted) | 20 | 200 | 0.65 s | 306.8/s | 6.1 | 44.9 | 67.3 | created 10, replayed 190 |
| simulated provider charge (ledger insert, own connection) | 8 | 400 | 0.71 s | 567.2/s | 8.8 | 27.9 | 57.4 | succeeded 400 |
| reconciliation of unresolved charges (worker cycles of 20, parallelism 4) | 4 | 200 | 1.78 s | 112.2/s | - | - | - | all succeeded (asserted) |
| closure applied through the inbox (record + refund start) | 1 | 200 | 2.15 s | 93.0/s | 9.8 | 15.4 | 18.8 | - |
| refunds sent and settled (worker cycles of 20, parallelism 4) | 4 | 200 | 2.55 s | 78.3/s | - | - | - | all refunded (asserted) |
| outbox relay drains a backlog to Kafka (includes host start) | 1 | 300 | 1.37 s | 219.5/s | - | - | - | - |
| inbox consumer applies a backlog of closures, 3 partitions (includes host start and group join) | 1 | 300 | 3.58 s | 83.7/s | - | - | - | - |
| payment request to `Confirmed`, end to end (sequential) | 1 | 30 | 12.38 s | - | 355.3 | 628.4 | 1575.9 | confirmed 30 |

**Reading them:**

- No request failed, timed out or was rejected in these runs; the outcome classes would show them (transient errors, `503`, rejections) because nothing is filtered.
- A create with its inline attempt runs five short SQL transactions (the create, the plan, the send mark, the answer, the lease release) and a ledger write; at 16 concurrent callers, row locks and the connection pool dominate. The timeout scenario is slower in total because each unresolved payment holds its first attempt's lease to the end of the request.
- The end-to-end latency is bounded below by the polling intervals of this test configuration (relays 100 ms, workers 200 ms) and includes two Kafka hops; p99 includes a consumer rebalance.
- **Bottlenecks:** the per-payment row lock serializes one payment's steps by design; the relay publishes sequentially (one leader per service, ADR-023); the simulator's ledger shares the database, so its writes compete with Payment's.

## 8. Deviations from the plan

- **`sim-duplicate-approve` was dropped.** A polling provider gives no second "response" to simulate; duplicate responses are covered by repeating calls under the same key (the ledger counts them, one charge), by duplicate answers to the aggregate, and by redelivered events.
- **`RequiresIntervention` from `Initiated`:** added to the transition table for a contradicting first answer (it resumes as `Unresolved`), and recorded in ADR-034.
- **The Payment service milestones** (foundation, domain, persistence, simulator, API, idempotency, outbox, consumer, worker) were committed together: the test projects reference all four layers, so a split would not have built commit by commit.
- **A defect found by the tests and fixed before commit:** a same-key duplicate that waited on the order's lock answered `409 payment-exists`; it now replays.

## 9. Production readiness gates

| Gate | Why |
|---|---|
| A real provider adapter behind `IPaymentProvider`, with the provider's own idempotency, query-by-key and settle semantics verified (`NotFound` is definitive only after the provider's settle time), and verified callbacks if the provider offers them | Only the simulator exists; `Production` startup is refused by design |
| PCI scope review of the chosen provider integration (tokenization on the client, no card data in any service) | Payments are simulated today |
| A payment window longer than 15 minutes, or a reservation extension at Inventory | 15 minutes (at most Inventory's 1 hour) is short for real payments; no extension exists (ADR-031 section 10) |
| A supported manual-compensation operation with its own audited history | Section 5 of the runbook allows only the requeue |
| Kafka production configuration (partitions, replication, mutual TLS) for `payment.events` and the two dead-letter topics | Local values only |
| Alerts on `payment.requires_intervention`, the oldest unresolved age, `awaiting_order_outcome` and the relay backlog | No exporter is wired yet (observability phase) |
| Retention of payments, transitions, operations and closures | Nothing is deleted in Phase 8 |
| CI verification of every suite, including the end-to-end project | Pending the owner's push |

## 10. Deferred

- Customer-requested refunds and cancellation of confirmed orders (ADR-013 rule 6), partial refunds
- Refund events and payment notifications (with Notification)
- Authorization and void, and capture after confirmation
- A second payment attempt after a decline
- Kafka trace headers (observability phase)

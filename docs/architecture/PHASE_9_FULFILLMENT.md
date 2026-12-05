# Phase 9: Fulfillment

- **Status:** **design accepted (2026-12-05); implementation in progress.** Sections 1, 2, 3, 4, 8, 9 and 10 describe the design and are complete. Sections 5, 6 and 7 are completed with the implementation. Nothing here is CI-verified or production-verified.
- **Decisions:** [ADR-037](../decisions/ADR-037-fulfillment-service-design.md) (the Fulfillment service), [ADR-038](../decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md) (Order's fulfillment snapshot and the intake), [ADR-039](../decisions/ADR-039-fulfillment-integration-events.md) (events, the consumer `fulfillment.orders`). Owner decisions taken with the plan: Order gets an internal snapshot endpoint and the Kafka contracts stay unchanged; no API container; no merchant cancel.
- **Contracts:** [FULFILLMENT_API_CONTRACT.md](../api/FULFILLMENT_API_CONTRACT.md) and [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md), and the planned addition of the snapshot endpoint to [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md) (with the Order milestone).
- **Operations:** `FULFILLMENT_OPERATIONS.md` is written with the operations milestone (local start, configuration, health, metrics, intake recovery, the dead-letter topic, migrations).

## 1. Scope

**Everything below is planned.** The rows become "delivered" with the implementation.

| Planned | Where |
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

*To be completed with the implementation (milestones M1 to M6).*

## 6. Test evidence

*To be completed with the implementation (milestones M2 to M8). No suite has been written or run for Phase 9 yet.*

## 7. Measurements

*To be completed with the opt-in measurements (milestone M7).*

## 8. Deviations from the prompt

These are differences between the Phase 9 prompt and the approved plan, decided by the owner or forced by the repository's conventions:

- **No Compose API container.** Compose holds infrastructure only and the repository has no Dockerfile, so Fulfillment follows the convention: `dotnet run` on 7108 and 5108, its own `FulfillmentDatabase` on the shared `sqlserver` container, and its topics in `kafka/topics.txt`. This is an owner decision.
- **The phase document is `docs/architecture/PHASE_9_FULFILLMENT.md`,** not `docs/PHASE_9_FULFILLMENT.md`. Every phase document lives in `docs/architecture/PHASE_*.md`, so the repository convention wins.
- **No merchant cancel.** Cancelling a paid, confirmed order needs the refund workflow of Order and Payment, which ADR-013 rule 6 keeps as a separate, undesigned workflow. A fulfillment cancelled alone would strand a charged order. The only cancellation is the defensive reaction to Order's closure events. This is an owner decision.
- **Order's events are unchanged.** `OrderConfirmed` does not carry what Fulfillment needs, and it cannot safely (section 2), so Order gains an internal snapshot endpoint instead (an owner decision, ADR-038).
- **A pre-existing, intermittent Order test failure** (found during Phase 9, not caused by it). `Order.IntegrationTests` `ReservationExpiredConsumerTests.ADuplicateDelivery_IsAppliedOnce_AndPublishesOneOrderExpired` sometimes fails in a full run of the project with `Topic test.order.duplicate.events.<guid>: the expected messages did not arrive within 00:01:00; read 0` (about 62 s). Evidence, same container recipe (SQL Server 2022 and Kafka, the full project each time):
  - at `70141e0`, the baseline before Phase 9, 1 failure in 8 full runs (the same failure);
  - at `45c1616`, the commit that added Order's snapshot endpoint, 1 failure in 2 runs;
  - at the Phase 9 working tree, 3 failures in about 10 runs.
  Run alone, the test passed 6 of 6 at the baseline, and the whole `ReservationExpiredConsumerTests` class passed 18 of 18. So the failure is not caused by the Fulfillment changes, and Order's code did not change in between except the new endpoint. The symptom is that the Order host's outbox relay published nothing at all to that test's own events topic within 60 s. The relay publishes only as the holder of the SQL Server application lock `outbox-relay`, which is per database, so a standby relay in the shared class database (for example an earlier test's host that has not yet released the lock) would produce exactly this. That cause is **not confirmed**: the failure did not reproduce in the last 6 runs, and no log of a failing run was captured. No fix was attempted, because a guess would not be test-only and clearly correct. Next step if it recurs: capture the `3301` and `3303` leadership log events of the failing run and add a wait for the relay's leadership to the harness. This is documented, not hidden: the test should not be read as proof that the relay is unreliable.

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

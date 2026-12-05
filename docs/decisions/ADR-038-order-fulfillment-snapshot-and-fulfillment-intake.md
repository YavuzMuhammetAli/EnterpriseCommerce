# ADR-038: Order Fulfillment Snapshot and the Fulfillment Intake

- **Status:** Accepted (2026-12-05, by the project owner, with the Phase 9 plan)
- **Date:** 2026-12-05
- **Phase:** 9 (Fulfillment)
- **Related:**
  - [ADR-013](ADR-013-saga-based-workflow-coordination.md): rule 4 (`OrderConfirmed` is published only after the checkout completed) and rule 5 (order snapshots are immutable)
  - [ADR-014](ADR-014-logical-tenant-isolation.md): a tenant ID is not proof
  - [ADR-017](ADR-017-token-session-and-protocol-strategy.md): `svc-` service clients and local token validation
  - [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md): the envelope, its 64 KiB limit, and section 4 (what a message never carries)
  - [ADR-031](ADR-031-order-service-and-checkout-saga.md): Order's lines are immutable snapshots; section 9 states that Order exposes no internal endpoint
  - [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md), [ADR-035](ADR-035-checkout-payment-and-order-confirmation.md) and [ADR-036](ADR-036-payment-events-and-multiple-inbox-consumers.md): Order's events, `Confirmed`, and the inbox consumers
  - [ADR-037](ADR-037-fulfillment-service-design.md): the Fulfillment service
  - [ADR-039](ADR-039-fulfillment-integration-events.md): the consumer `fulfillment.orders` and Fulfillment's own events
- **Amends:** ADR-031 section 9, the sentence "No internal endpoint is exposed by Order" (section 1 below). ADR-031's status line points here. [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md) sections 1 and 8 say the same and are updated with the endpoint's implementation.
- **Design and evidence:** [PHASE_9_FULFILLMENT.md](../architecture/PHASE_9_FULFILLMENT.md). **Contracts:** [FULFILLMENT_API_CONTRACT.md](../api/FULFILLMENT_API_CONTRACT.md) and [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md).

## Context

- **Fulfillment must know what to pack.** `OrderConfirmed` v1 carries `orderNumber`, `status`, `total`, `paymentId`, `confirmedAtUtc` and `orderVersion`. The envelope adds `tenantId` (the merchant) and `aggregateId` (the order ID). It has **no lines and no customer subject.**
- **That is deliberate.** ORDER_EVENTS.md and ADR-023 section 4 keep the customer subject, line contents and addresses out of messages.
- **Order has no internal endpoint** (ADR-031 section 9, ORDER_API_CONTRACT section 8). Cart, Inventory, Payment and Catalog have internal or public reads for their callers, and Order does not yet.
- **Owner decision (Phase 9 plan):** Order gets a new internal fulfillment-snapshot endpoint, Fulfillment fetches the snapshot through a **durable intake**, and the Kafka contracts stay unchanged.
- **Closures.** Order emits `OrderCancelled` and `OrderExpired` for orders that never reached `Confirmed`. Fulfillment consumes them (ADR-039), and the order of events matters for them (section 5).

## Decision

### 1. Order's internal fulfillment-snapshot endpoint

`GET /internal/v1/orders/{orderId:guid}/fulfillment-snapshot`

- **Caller and authorization:**
  - a service token (`ec_ptype=service`), audience `order-api` (a new `ServiceAudience` in Order's security settings)
  - scope `svc.order.fulfillment-snapshots`
  - a client in `Order:FulfillmentSnapshots:AllowedClientIds`, **empty by default**, accepting only `svc-` client IDs. Deployment configuration adds `svc-fulfillment`.
  - a user token, a service token of another audience or scope, or a client outside the allow-list is refused (`401`, `403`)
- **Answers:**
  - `200` with the snapshot below, `Cache-Control: no-store`
  - `404 order-not-found`: no such order
  - `409 order-not-confirmed`: the order exists in another status. `Confirmed` is the only status that answers `200`.
- **The snapshot:**

  ```json
  {
    "orderId": "0193c0a0-0000-7000-8000-000000000001",
    "tenantId": "0193b6a0-11aa-7bbb-8ccc-0d0e0f101112",
    "orderNumber": "EC-0000000042",
    "customerSubject": "0193b6a1-aaaa-7bbb-8ccc-0d0e0f101113",
    "currency": "EUR",
    "confirmedAtUtc": "2026-12-05T10:00:03+00:00",
    "orderVersion": 5,
    "lines": [
      {
        "lineNumber": 1,
        "productId": "0193b6a2-2222-7333-8444-555566667777",
        "variantId": "0193b6a2-2222-7333-8444-555566668888",
        "sku": "BS-M",
        "name": "Blue shirt",
        "options": [ { "key": "size", "value": "M" } ],
        "quantity": 3
      }
    ]
  }
  ```

- **What it omits on purpose:** unit prices, line totals, the total, images, the payment, the reservation and the idempotency data. Fulfillment needs none of them.
- **What it carries that no event may:** `customerSubject`. The subject crosses one authenticated, allow-listed, HTTPS service call and lands in Fulfillment's database for read authorization (ADR-037 section 7). It is never logged and never put in a message.
- **The read side** is a query on Order's existing read model (`OrderQueries`), not a domain change. The lines are the order's immutable snapshots (ADR-013 rule 5), so a repeated call returns identical content.
- **The Gateway never routes it.** `/internal/**` stays blocked globally.

### 2. Why an endpoint and not a richer `OrderConfirmed`

Adding the lines (and the subject) to `OrderConfirmed` was rejected for three independent reasons:

- **The envelope can overflow, and the failure would hit Order's confirmation.**
  - `IntegrationEventSerializer.Options` sets no encoder, so System.Text.Json's **default encoder escapes every non-ASCII character as `\uXXXX`: six bytes for each UTF-16 code unit**, even though the envelope is UTF-8.
  - An order has up to 50 lines and each name is up to 200 characters. A non-ASCII name costs up to 1,200 bytes, so **50 lines of names alone can reach 60,000 bytes.** The line's two GUIDs, SKU, options and keys then push the envelope past `OutboxMessage.EnvelopeMaxBytes` (65,536 bytes). With ASCII only, 50 lines with ten options each at their limits (40-character keys, 100-character values) overflow it as well.
  - The serializer throws `InvalidOperationException` when the envelope exceeds the limit, and the outbox table has a check constraint on the same limit. `OrderConfirmed` is staged **inside Order's own confirmation transaction**, so such an order could **never be confirmed**, although it was paid and its stock is about to be committed. Raising the limit would change the platform-wide contract for one consumer.
- **The customer subject must not go into Kafka.** ADR-023 section 4 and ORDER_EVENTS.md ("Never in a message") exclude the subject and the line contents, because a subject is pseudonymous personal data that would stay in the topic beyond the owning service's control, for the topic's retention and in every consumer group.
- **A snapshot read keeps the event a notification of a fact,** with a small, stable payload that every consumer (Payment today, Notification tomorrow) can read, and it keeps `OrderConfirmed` v1 unchanged. A richer event would also require version 2 and a dual publication for a need that only one consumer has.

**The cost** is a synchronous dependency: Fulfillment can create a fulfillment only while Order answers. The durable intake (section 3) turns that into a retry, never a lost order.

### 3. The intake

`OrderIntakes` (primary key `OrderId`) is Fulfillment's durable to-do list **and** its closure tombstone (section 6).

- **Columns:** `OrderId`, `TenantId`, `OrderNumber`, `State`, `ConfirmedEventId`, `CorrelationId`, `Attempts`, `NextAttemptAt`, `LeaseUntil`, `LastError` (a bounded code, never customer data), `CreatedAt`, `UpdatedAt`.
- **States:** `AwaitingSnapshot` → `Fulfilled`, or → `Closed`, or → `Rejected`. Nothing leaves `Fulfilled`, `Closed` or `Rejected` except the operator requeue of a `Rejected` intake (section 7).
- **The consumer's effect of `OrderConfirmed`,** in the transaction of its `ProcessedEvents` record:

  | The intake is | Effect |
  |---|---|
  | none | An `AwaitingSnapshot` intake is inserted: `TenantId` and `OrderId` from the envelope, `OrderNumber` from the payload, the event's ID and correlation ID, `NextAttemptAt` now |
  | `Closed` | No effect: the order closed first (section 6) |
  | `AwaitingSnapshot`, `Fulfilled` or `Rejected` | No effect |
  | another tenant's (a different `TenantId`) | **Ignored and logged at Warning,** as Order ignores a mismatching tenant. The record is still written. |

- **The worker** (a `BackgroundService` on every instance; per-row leases make a leader unnecessary):
  1. Claims due intakes with `UPDATE TOP (n) ... WITH (UPDLOCK, READPAST, ROWLOCK)`, setting `LeaseUntil` on SQL Server's clock. This is the lease technique of Order's saga worker and Payment's worker (ADR-034 section 7).
  2. Calls the snapshot endpoint **outside any transaction,** with Fulfillment's service token, and the intake's correlation ID.
  3. On `200`, opens **one transaction** that:
     - re-locks the intake row (`UPDLOCK, HOLDLOCK`) and checks it is still `AwaitingSnapshot`. If it is `Closed`, the snapshot is discarded.
     - inserts the `Fulfillment`, its lines and its first history row
     - inserts the `FulfillmentCreated` outbox row, with `causationId` = `ConfirmedEventId` and `correlationId` = the intake's
     - marks the intake `Fulfilled`
  4. A lost lease discards the result, and the next holder repeats the idempotent call. The unique `OrderId` makes a duplicate creation impossible.
- **Results of the call:**

  | Result | Effect |
  |---|---|
  | `200` and a valid snapshot | creation, as above |
  | `404 order-not-found` or `409 order-not-confirmed` | `Rejected`: an error log and a metric. Order confirmed this order moments ago, so either answer is a contract violation, not a retry case. |
  | `200` with a snapshot that fails validation: another `orderId`, another `tenantId` than the intake's, no lines, more than 50 lines, a limit exceeded | `Rejected` (ADR-014: the tenant of the event and the tenant of the snapshot must agree) |
  | no usable answer: Order unreachable, `5xx`, a timeout, no service token, `401`, `403` | `Unavailable`: `Attempts` increases, the lease is released, and `NextAttemptAt` follows an exponential backoff from 1 second, doubling to a **5-minute cap**, with ±20 % jitter. **Retried forever:** a paid order must be fulfilled, and no deadline applies. |

- **Health:** `/health/intake` reports `Degraded` when the oldest `AwaitingSnapshot` intake is older than a configured threshold, and the metrics show pending count, oldest age and attempts by outcome (ADR-037 section 10).

### 4. What Fulfillment trusts

- **Authorization rests on the authenticated service clients,** never on a request value. The snapshot endpoint is called with `svc-fulfillment`, and Order's allow-list decides.
- **The tenant is cross-checked twice:** the event's `tenantId` is stored in the intake, and the snapshot's `tenantId` must equal it. A fulfillment is therefore never created under a tenant the event did not state.
- **A snapshot is immutable at Fulfillment.** Fulfillment copies it once at creation. A later Order change (none exists today) never alters a fulfillment's lines.

### 5. The ordering analysis

- **The key is the tenant ID** (ADR-023 section 2, ORDER_EVENTS.md). All of a merchant's order events go to one partition, and the consumer processes a partition in order, so **one order's events are consumed in the order Order committed them.**
- **Order never emits a closure after `OrderConfirmed` today.** This was read from the code and the contracts:
  - `OrderCancelled` is emitted only by `CustomerOrder.Cancel`, which answers `NotCancellable` unless the status is `AwaitingPayment` (and the payment has not succeeded).
  - `OrderExpired` is emitted only by `CustomerOrder.Expire`, which returns `false` unless the status is `AwaitingPayment`.
  - `OrderConfirmed` is emitted only at `AwaitingPayment` → `Confirmed`. **`Confirmed` has no outgoing transition.** `CheckoutFailed` and a declined payment (`PaymentDeclined`) emit no event.
  - So for one order, `OrderConfirmed` and a closure are **mutually exclusive:** each leaves `AwaitingPayment` in a different direction, once.
- **Closure before confirmation is therefore unreachable today,** and so is a closure after Fulfillment created the fulfillment. Both are **defensive paths:** implemented, tested, and documented as unreachable today. They exist because three things can change that:
  - a future workflow that cancels a confirmed order (ADR-013 rule 6) would emit a closure **after** `OrderConfirmed`
  - a dead-letter redrive, an offset reset or a rebuild replays messages out of their original interleaving
  - an at-least-once redelivery can repeat either event at any time
- **The defensive rules** (section 6) make the result independent of arrival order, so no future change to Order can silently create a fulfillment for a cancelled order or lose a closure.

### 6. Closure tombstones

- **A closure** (`OrderCancelled` or `OrderExpired`), in the transaction of its record:

  | The intake is | Effect |
  |---|---|
  | none | A `Closed` intake is inserted (the **tombstone**). A later `OrderConfirmed` for the order is a no-op. |
  | `AwaitingSnapshot` | `Closed`. A worker holding a lease discards its snapshot at its final re-lock (section 3). |
  | `Fulfilled` | The fulfillment is locked and the closure rules of ADR-037 section 6 apply: `Cancelled` and `FulfillmentCancelled` before dispatch, the intervention flag after |
  | `Rejected` | `Closed`: a closed order is never fetched again, and the operator requeue (section 7) applies to `Rejected` only |
  | `Closed`, another tenant's | No effect (another tenant: logged at Warning). The record is still written. |

- **A tombstone is written for every unconfirmed order that closes,** because every such closure finds no intake: each cancelled order and each expired checkout (an abandoned payment window, an expired reservation) produces one. **Tombstones will therefore outnumber fulfillments,** since many checkouts never reach `Confirmed`.
- **Tombstones are never deleted in Phase 9.** Each is one small row, and its retention is a production gate with the fulfillments' (PHASE_9_FULFILLMENT.md section 9). The gate must bound a tombstone's lifetime by the **longest possible replay window:** the source topic's retention (7 days), the dead-letter topic's (14 days) and a redrive margin. A tombstone deleted earlier could let a replayed `OrderConfirmed` create a fulfillment for a closed order. The cleanup is not implemented in Phase 9.

### 7. Failure and recovery

- **Kafka is a prerequisite of creating fulfillments, never of safety.** Without Kafka, `OrderConfirmed` is not consumed and no intake exists. Order's confirmation, Payment and Inventory are unaffected, and the topic's retention (7 days) bounds how long a consumer may be down before a designed backfill is needed (ADR-023 section 7).
- **A snapshot outage** leaves intakes `AwaitingSnapshot`, retried forever with a capped backoff, visible in `/health/intake` and the metrics.
- **A `Rejected` intake needs a person.** The runbook (`FULFILLMENT_OPERATIONS.md`, written with the Phase 9 operations milestone) returns it to `AwaitingSnapshot` with one idempotent SQL statement (`WHERE State = 'Rejected'`) and records the operator, as Order's and Payment's requeues do.
- **A restart loses nothing:** every intake is a row with a due time.

### 8. Changes outside Fulfillment

- **Order** gains the endpoint (section 1), a read query, its settings (`ServiceAudience`, `FulfillmentSnapshots:AllowedClientIds`) and tests (policy, allow-list, `404`, `409`, `200` and `no-store`). **No domain change, no event change and no migration.** The change is backward compatible.
- **Identity** gains the client `svc-fulfillment` in the development registration (`deploy/dev/bff-dev-keys.cs`), with the scopes `svc.order.fulfillment-snapshots` and `svc.tenant-merchant.membership-verification`. The Order allow-list entry is generated, never committed.
- **ORDER_API_CONTRACT.md** and ORDER_OPERATIONS.md are updated when the endpoint is implemented.

## Consequences

- **Positive:**
  - `OrderConfirmed` and every Kafka contract stay unchanged, and no subject or line content enters a message.
  - The snapshot has no size limit problem, whatever the characters of a product name.
  - Creation survives an Order outage, a Fulfillment restart, a duplicate, a lost lease and an out-of-order closure, with one fulfillment per order.
  - The same table is the retry queue and the tombstone, so there is one place to look.
- **Negative:**
  - Fulfillment depends synchronously on Order for creation (not for anything else), and a long Order outage delays fulfillments.
  - Order gains its first internal endpoint, and an allow-list to operate.
  - The customer subject is stored in a second database.
  - Intakes and tombstones accumulate until a retention policy exists. Tombstones are written for every closed unconfirmed order, so they outnumber fulfillments.

## Alternatives considered

- **Extend `OrderConfirmed` with the lines and the subject:** see section 2: it can exceed the envelope limit inside Order's confirmation transaction, and it puts the subject into Kafka. Rejected.
- **A new `OrderFulfillmentRequested` event with a separate payload:** it has the same size and subject problems, and it adds a second fact for the same moment. Rejected.
- **Raising `EnvelopeMaxBytes` or switching the serializer to an unescaped encoder:** it changes the contract of every producer and consumer, for the sake of one consumer that can read an endpoint instead. Rejected.
- **Fulfillment reading Order's database:** forbidden by ADR-003.
- **A snapshot fetch inside the consumer's transaction:** a slow or failing Order would hold the partition and a database transaction, and a transient outage would back up every order of the tenant. The intake decouples consumption from the call. Rejected.
- **Order pushing the snapshot to Fulfillment:** it needs a Fulfillment internal endpoint, an outbox-like retry in Order, and Order knowing Fulfillment. The pull keeps Order unaware of its consumers. Rejected.
- **No tombstone (dropping a closure that finds no intake):** a closure that arrives first would be lost, and a later `OrderConfirmed` would create a fulfillment for a closed order. Rejected, even though the path is unreachable today.

# ADR-033: Order Integration Events and the Inbox Consumer

- **Status:** Accepted (2026-11-28, by the project owner, with the Phase 7 plan). Section 1 (`OrderConfirmed`) and section 4 (several consumers per service) amended by [ADR-036](ADR-036-payment-events-and-multiple-inbox-consumers.md) (2026-11-29, Phase 8).
- **Date:** 2026-11-28
- **Phase:** 7 (Order)
- **Related:**
  - [ADR-005](ADR-005-kafka-for-asynchronous-communication.md) and [ADR-012](ADR-012-transactional-outbox-and-asynchronous-commands.md): Kafka and the outbox direction
  - [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md): the outbox and the consumer rules. **This ADR implements its section 7 with the first consumer.**
  - [ADR-028](ADR-028-inventory-integration-events-and-shared-outbox-building-block.md): Inventory's events and the shared outbox block
  - [ADR-031](ADR-031-order-service-and-checkout-saga.md): the facts these events state
- **Amends:**
  - ADR-023 section 2, the ordering guarantee, **for the Order producer only**: per aggregate (section 2 below), as ADR-028 did for Inventory
  - ADR-028 section 4, the block's contents: the block now also holds the consumer and inbox code (section 4)
  - Both status lines point here.
- **Interprets:** ADR-023 section 7's two dead-letter sentences (section 5 below), by owner decision.
- **Contracts:** [ORDER_EVENTS.md](../events/ORDER_EVENTS.md), and the consumer rules in [docs/events/README.md](../events/README.md#consumer-processing).

## Context

- **Order states facts that Payment (Phase 8) will need:**
  - an order awaits payment, with its amount and deadline
  - an order was cancelled or expired, so collecting must stop
- **Order is the first consumer.** It reacts to Inventory's `ReservationExpired` (ADR-013 rule 7, ADR-028). ADR-023 section 7 fixed the consumer rules "with the first consumer", and PHASE_3_S4_EVENT_FLOW.md section 8 lists the acceptance tests C1 to C6 that bind it.
- **Confluent.Kafka is allowed only in `EnterpriseCommerce.BuildingBlocks.Messaging`** (ADR-028 section 4, `MessagingBoundaryTests`).
- **Runtime JSON Schema validation has no approved package.** Corvus.Json.Validator is test-only, and JsonSchema.Net and NJsonSchema were rejected.
- **ADR-023 section 7 contains two dead-letter sentences that disagree:**
  - "Malformed messages, or messages that keep failing, go to the consumer group's dead-letter topic"
  - "Dead-letter topics are only for messages that fail the envelope or payload schema, or whose headers disagree with the body"

## Decision

### 1. Order's events

- **Topic `order.events`, producer `order`.**
  - The key is the merchant's tenant ID (ADR-023 section 2), and `aggregateId` is the order ID.
  - Locally and in CI: 3 partitions, replication factor 1, 7 days.
- **All three events are version 1, with `publishedVersions: [1]`:**

  | Event | Emitted when | Payload |
  |---|---|---|
  | `OrderAwaitingPayment` | `Pending` → `AwaitingPayment` | `orderNumber`, `status`, `total {amount, currency}`, `lineCount`, `paymentDueAtUtc`, `orderVersion` |
  | `OrderCancelled` | `AwaitingPayment` → `Cancelled` | `orderNumber`, `status`, `reason` (open set), `orderVersion` |
  | `OrderExpired` | `AwaitingPayment` → `Expired` | `orderNumber`, `status`, `reason` (open set), `orderVersion` |

- **No other event.** No consumer needs a `Pending` order or a failed checkout: Payment never sees an order that did not await payment. `OrderCreated` and `OrderCheckoutFailed` would be published for nobody. `OrderConfirmed` arrives in Phase 8 (ADR-013 rule 4).
- **Never in a message** (ADR-023 section 4):
  - the customer subject
  - the cart, line contents and addresses
  - idempotency keys and request hashes
  - reservation IDs
  - service clients and tokens

  **Phase 8 decides how Payment verifies that a payer owns an order.** One option is an internal order read. The other is a v2 with a subject, which needs that phase's accepted contract.
- **Metadata.**
  - An event caused by an HTTP request carries its correlation ID as both `correlationId` and `causationId`.
  - An event caused by a consumed message carries that message's `correlationId`, with its `eventId` as `causationId`.
  - An event caused by the saga worker carries the order's checkout correlation ID as both.

### 2. Ordering for Order (amends ADR-023 section 2 for Order)

- **Per order, in commit order.**
  - Every transition locks the order row before it inserts outbox rows, in the same transaction (ADR-031 section 7).
  - The relay publishes sequentially in `Sequence` order, so one order's events arrive in commit order on the tenant's partition.
  - `orderVersion` lets a consumer verify that order.
- **Across the orders of one merchant, order is not guaranteed:** Order does not serialize a merchant's orders.

### 3. The outbox

The shared relay of `BuildingBlocks.Messaging`, unchanged:

- `AddSqlServerOutboxRelay<OrderDbContext>` with Order's profile: sections `Order:Outbox` and `Order:Kafka`, client ID and lock application `order-outbox-relay`, meter `EnterpriseCommerce.Order.Outbox`
- Domain events are mapped at `SaveChanges` by one explicit mapper.
- `/health/outbox` is outside readiness.
- Without Kafka settings, the relay is disabled in Development, and the service refuses to start elsewhere.

### 4. The consumer and its inbox, in `BuildingBlocks.Messaging` (amends ADR-028 section 4)

**The consumer code lives in the block,** because ADR-028 confines Confluent.Kafka there. It is technical code only, with no business type. A service supplies its handlers and its `DbContext`. This applies ADR-023 section 8 to consumer code with its first user, instead of letting Order reference Kafka.

**The block's consumer parts:**

| Part | Rule (ADR-023 section 7) |
|---|---|
| `ProcessedEvents` (EF mapping `MapProcessedEvents`) | Primary key (`Consumer`, `EventId`), where `Consumer` is the consumer group. `EventType`, `EventVersion` (diagnostic, never part of the key) and `ProcessedAt`. |
| The envelope reader | Hand-written validation that mirrors `envelope.v1.schema.json`. It also requires `eventVersion` in `publishedVersions`, the size at most 64 KiB, and Kafka headers that agree with the body. A test checks it against the committed schema with Corvus. |
| The version selector | Given the supported set `S`, the preferred version `p` and `publishedVersions` `P`: select `p` if it is in `P`, otherwise the highest version in both `S` and `P`. No common version means unsupported. |
| The handler port | A service registers an event type, its supported versions, its preferred version (a setting, validated to lie in `S`), a payload validator per version, and an apply function. |
| The inbox store | In **one transaction** on the service's `DbContext`: insert the record, run the apply function (which may write outbox rows), commit. A primary-key conflict means the fact was already applied: roll back without effect and acknowledge. |
| The Kafka loop | Manual offset store after a message is finished, with auto-commit of stored offsets only. Each partition is processed sequentially. |

**The outcome of each message:**

| Message | Record | Offset | Logged |
|---|---|---|---|
| Valid, selected version, applied | written with the effect | stored | Debug |
| Valid, selected version, already recorded (a duplicate) | none | stored | Debug |
| Valid, supported version that is not selected | none | stored | Information |
| Valid, unsupported event type or version | none | stored | Debug for event types the consumer never handles, Information for an unsupported version |
| Envelope or payload invalid; headers disagree with the body; `eventVersion` not in `publishedVersions` | none | stored **after** the dead-letter write | Warning |
| A deterministic processing failure that persists after `MaxProcessingAttempts` (5) | none | stored **after** the dead-letter write | Error |
| A transient failure (SQL Server unavailable, a timeout, a deadlock) | none | **not stored**: retried with capped backoff (1 s to 60 s), blocking the partition | Warning |

- **An unknown open-set value is a valid message.** It is processed with the raw value kept, and it fails closed. It is logged at Warning and counted, but never retried or dead-lettered.
- **The tenant is validated:** every effect is scoped to the envelope's `tenantId`.
- **Configuration and defaults:**
  - The consumer is disabled with a warning in Development without a broker. Elsewhere it requires mutual TLS, as the relay does.
  - Consumer group: `<service>.<purpose>`.
  - Dead-letter topic: `<group>.dlt`. Locally it has 3 partitions, replication factor 1 and 14 days.
  - Records are kept for 30 days by default and never fewer than 8, so at least the topic's 7 days plus a replay day. Every consumer instance deletes expired records hourly, in bounded batches by age; concurrent deletions are harmless.
- **Observability:** a health check (`Degraded` when the consumer stopped, is backing off, or has not polled lately), a meter `consumer.*` with bounded tags, and log event IDs 3350 to 3399.

### 5. Dead-letter scope (interprets ADR-023 section 7, by owner decision)

Both sentences hold, each for its own kind of failure:

- **A message the schema rejects** (envelope, payload, or a header disagreeing with the body) goes to the dead-letter topic at once. It is a producer defect.
- **A schema-valid message whose processing fails deterministically** goes to the dead-letter topic after `MaxProcessingAttempts`, with the reason `processing-failed`. This is "messages that keep failing": a consumer defect that would otherwise block its partition forever.
- **A transient infrastructure failure is never dead-lettered.** It is retried while the partition stays blocked, because dead-lettering on an outage would discard valid facts.
- **Unsupported, not-selected and unknown-value messages** are never failures (ADR-023 section 7).
- A dead-lettered message keeps its original bytes and headers, plus `dlt-reason`, `dlt-source-topic`, `dlt-source-partition` and `dlt-source-offset`. If writing the dead letter fails, the offset is not stored and the message is retried.

### 6. Order's consumer

- **Group `order.inventory-reservations`**, which reads `inventory.events`. Its dead-letter topic is `order.inventory-reservations.dlt`.
- **Supported:** `ReservationExpired` v1 only (`S = {1}`, `p = 1`). Every other Inventory event type is unsupported and acknowledged without a record. `StockLevelChanged` alone is high-volume, so it is logged at Debug.
- **The effect** (ADR-031 section 6):
  - The order is found by the envelope's `tenantId` and the payload's `reference` (`order-{orderId}`). It is checked against the recorded reservation ID (`aggregateId`) once one is known.
  - An awaiting order becomes `Expired` (`ReservationExpired`).
  - A `Pending` order whose reservation was never recorded becomes `CheckoutFailed` (`ReservationExpired`), and its reservation is recorded as expired.
  - A saga releasing after a cancellation completes, because its reservation has ended.
  - A terminal order, an unknown reference or another tenant's order is a **no-op that is still recorded**: the fact was applied and has no effect.
- **The payload's `status` is informational.** The event type states the expiry. An unknown `status` value is logged and counted, and the effect still follows the event type.
- **Kafka is never a prerequisite** for checkout or reads. The saga reconciles expiry by its own deadline even without the event.

### 7. Trace context

W3C trace context crosses HTTP automatically through `HttpClient`. **Kafka trace headers stay deferred to the observability phase,** as ADR-023 section 4 states. Until then, `correlationId` and `causationId` link the flow in the logs.

## Consequences

- **Positive:**
  - The consumer rules of ADR-023 are implemented once, in reviewed technical code, with acceptance tests.
  - Kafka stays confined to the block.
- **Positive:**
  - Payment (Phase 8) has the facts it needs, without the customer's identity in a message.
  - Order's correctness never depends on Kafka: the saga reconciles expiry itself.
- **Negative:**
  - The block grows. A change to it affects every service's tests, which all run in CI.
  - Order's per-aggregate order is weaker than Tenant & Merchant's per-tenant order.
- **Negative:**
  - Schema validation at runtime is hand-written, kept equivalent to the schemas by tests, not by a validator.
  - A consumer defect dead-letters valid facts after 5 attempts. They are kept in the DLT for replay after the fix.

## Alternatives considered

- **Confluent.Kafka in `Order.Infrastructure`:** it contradicts ADR-028 and its architecture test. Rejected.
- **A runtime JSON Schema validator:** a new production dependency category without an accepted review, and the rejected candidates had licence issues. Rejected for hand-written validation checked against the schemas by tests.
- **`OrderCreated` and `OrderCheckoutFailed`:** they have no consumer. Rejected (no unnecessary events).
- **The customer subject in `OrderAwaitingPayment`:** ADR-023 section 4 excludes subjects unless an accepted contract needs them, and Payment's contract does not exist yet. Deferred to Phase 8.
- **Dead-lettering only schema failures (halting on a persistent processing failure):** one defective message would stop the partition until an operator acts. Rejected by the owner.
- **Consuming `ReservationReleased` and `ReservationCommitted`:** Order learns both from its own calls' answers. Rejected.
- **Not recording no-op facts (unknown or foreign references):** it saves rows, but it departs from "a selected version that is processed writes its record", and it makes duplicates indistinguishable from unprocessed facts. Rejected.

# ADR-039: Fulfillment Integration Events and Its Consumer

- **Status:** Accepted (2026-12-05, by the project owner, with the Phase 9 plan)
- **Date:** 2026-12-05
- **Phase:** 9 (Fulfillment)
- **Related:**
  - [ADR-005](ADR-005-kafka-for-asynchronous-communication.md): Kafka for asynchronous communication
  - [ADR-013](ADR-013-saga-based-workflow-coordination.md): rule 4, and the checkout's follow-up workflows
  - [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md): the envelope, versioning, the outbox and the consumer rules
  - [ADR-028](ADR-028-inventory-integration-events-and-shared-outbox-building-block.md) and [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md): the shared building block and per-aggregate ordering
  - [ADR-036](ADR-036-payment-events-and-multiple-inbox-consumers.md): the inbox consumer per profile, and `OrderConfirmed`
  - [ADR-037](ADR-037-fulfillment-service-design.md): the lifecycle these events state
  - [ADR-038](ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md): the intake that these events and the consumer serve
- **Amends:** ADR-023 section 2, the ordering guarantee, **for the Fulfillment producer only**: per fulfillment (section 2 below), as ADR-028, ADR-033 and ADR-036 did for Inventory, Order and Payment.
- **Contracts:** [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md) and [ORDER_EVENTS.md](../events/ORDER_EVENTS.md).

## Context

- **SERVICE_CATALOG section 8** says Fulfillment "publishes fulfillment progress for others to consume", and ADR-013 names Notification as a later follower of the checkout. Neither consumer exists yet.
- **Fulfillment consumes Order's facts** to create fulfillments and to learn closures (ADR-038). The inbox building block already runs one consumer per profile (ADR-036 section 4).
- **The accepted rules bind this producer:** versioned contracts, a transactional outbox, idempotent consumers, no sensitive data in messages (ADR-023 sections 3, 4 and 7).
- **ADR-033 and ADR-036 rejected events that nobody needs** (`OrderCreated` and the refund events were "published for nobody"). The four events below are different in one respect: SERVICE_CATALOG section 8 names the publication of fulfillment progress, and they state exactly the facts a customer-facing notification needs. They are published on that basis, and no other fulfillment event is (section 1). This is a deliberate, recorded exception: no consumer exists yet.

## Decision

### 1. Fulfillment's events

- **Topic `fulfillment.events`, producer `fulfillment`.**
  - The key is the merchant's tenant ID (ADR-023 section 2), and `aggregateId` is the fulfillment ID.
  - Locally and in CI: 3 partitions, replication factor 1, 7 days.
- **Four events, all version 1 with `publishedVersions: [1]`.** Every payload carries `orderId`, `orderNumber`, `status` and `fulfillmentVersion`:

  | Event | Emitted when | Adds |
  |---|---|---|
  | `FulfillmentCreated` | creation: none → `Pending` | `lineCount` (1 to 50) |
  | `ShipmentDispatched` | `Packed` → `Shipped` | `providerKind`, `carrierName`, `trackingReference` (optional, may be `null`), `dispatchedAtUtc` |
  | `FulfillmentDelivered` | `Shipped` → `Delivered` | `deliveredAtUtc` |
  | `FulfillmentCancelled` | `Pending`, `Preparing` or `Packed` → `Cancelled` | `reason` (open set: `OrderCancelled`, `OrderExpired`) |

- **No other event.**
  - **Preparing and packing** are internal progress that no consumer needs. A notification about packing has no accepted use.
  - **Shipment registration, amendments and tracking updates** before dispatch are merchant drafts. `ShipmentDispatched` states the final values.
  - **The intervention flag** (a closure after dispatch) is an operator signal, carried by a metric and a log, not by an event.
  - They arrive with the first consumer that needs them, as ADR-033 and ADR-036 decided for theirs.
- **Never in a message:**
  - the customer subject
  - the merchant's **note**, and every actor or user subject
  - line contents, prices and any address
  - idempotency data and tokens

  **The tracking reference and the carrier name are in `ShipmentDispatched`** because a customer notification needs exactly these two. They are merchant-entered business references, not personal data about the customer, and a tracking reference is a lookup key at a carrier, not a credential. Document and review this decision again with the first real carrier adapter.

### 2. Ordering for Fulfillment (amends ADR-023 section 2 for Fulfillment)

- **Per fulfillment, in commit order.** Every change locks the fulfillment row before it inserts outbox rows, and the relay publishes in `Sequence` order. `fulfillmentVersion` lets a consumer verify that order or ignore an older state.
- **`fulfillmentVersion` increases with every change of the aggregate,** including changes that emit no event (a start, a packing, a shipment registration, a tracking update). **A consumer therefore sees gaps in `fulfillmentVersion`, never a guarantee of consecutive values.**
- **Across a merchant's fulfillments, order is not guaranteed.**

### 3. Metadata

- The causation of every message is stated in [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md):
  - **creation:** correlation is the consumed `OrderConfirmed`'s correlation, causation its `eventId` (ADR-038 section 3)
  - **a closure:** correlation is the consumed message's, causation its `eventId`
  - **a merchant request:** the request's `X-Correlation-ID` for both

### 4. The consumer `fulfillment.orders`

| Group | Topic | Dead-letter topic | Supported (`S = {1}`, `p = 1`) | Settings section |
|---|---|---|---|---|
| `fulfillment.orders` | `order.events` | `fulfillment.orders.dlt` | `OrderConfirmed`, `OrderCancelled`, `OrderExpired` | `Fulfillment:Consumer` |

- **The Kafka client ID** is `fulfillment-order-consumer`.
- **`OrderAwaitingPayment` is unsupported:** it is acknowledged without a processed-event record, and logged at Debug. A fulfillment is concerned with confirmed orders only.
- **Handlers** (`OrderConfirmedHandler`, `OrderCancelledHandler`, `OrderExpiredHandler`) are registered for this consumer only (ADR-036 section 4) and follow the validation shape of Payment's handlers for the same topic. Their effects are in ADR-038 sections 3 and 6. Each is scoped to the envelope's `tenantId`: another tenant's order is a recorded no-op, logged at Warning.
- **The dead-letter topic `fulfillment.orders.dlt`:** 3 partitions, replication factor 1, 14 days locally (twice the source topic's retention, as for the other dead-letter topics).
- **The block's rules apply unchanged:** the envelope and payload schemas decide dead-lettering, an unsupported or not-selected version is acknowledged without a record, a deterministic processing failure is dead-lettered after 5 attempts, and a transient database failure blocks the partition and is retried.
- **Processed-event records** are kept 30 days (never fewer than 8) by the building block's existing cleanup.
- **Kafka is a prerequisite of creating fulfillments only** (ADR-038 section 7). Payment, Order and Inventory never depend on it.

### 5. Topics

`deploy/docker/kafka/topics.txt` gains:

| Topic | Partitions | Replication | Retention |
|---|---|---|---|
| `fulfillment.events` | 3 | 1 | 7 days |
| `fulfillment.orders.dlt` | 3 | 1 | 14 days |

On a broker created before Phase 9, run `docker compose --profile kafka run --rm kafka-init` once.

### 6. Contracts and tests

- **Prose contract:** [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md).
- **JSON schemas and golden samples:** `docs/events/schemas/fulfillment/<EventType>.v1.schema.json` and `samples/<EventType>.v1.json`, committed with the messaging milestone.
- **Contract tests** (Corvus.Json.Validator, test-only) follow Order's `IntegrationEventContractTests`: the exporter's schema against the committed schema, the samples' round trip, and the mapper's conformance with the samples.
- **No new package.**

## Consequences

- **Positive:**
  - Fulfillment's facts are versioned, outbox-published and ordered per fulfillment, with no personal data and no merchant note.
  - Notification (or an Order status mirror) can start from `fulfillment.events` without a change to Fulfillment.
- **Positive:** a second consumer group (`fulfillment.orders`) on `order.events` reuses the block unchanged, as `payment.orders` does.
- **Negative:**
  - **The four events have no consumer yet.** They cost an outbox row each and a topic to monitor, and they commit the project to a contract before a consumer exists. Only four small events with the fields a customer notification needs are published to limit that.
  - Gaps in `fulfillmentVersion` surprise a consumer that expects consecutive values. The contract says so.
  - A second consumer group now reads `order.events` (`payment.orders` and `fulfillment.orders`), and one more dead-letter topic needs monitoring.

## Alternatives considered

- **An event for every transition (`FulfillmentPreparing`, `FulfillmentPacked`, `ShipmentRegistered`):** no consumer needs them, and they would turn merchant drafts into public facts. Rejected until a consumer needs them.
- **No events until Notification exists:** it avoids an unused contract, but SERVICE_CATALOG names the publication, the outbox is already built and tested for the pattern, and the contract is cheaper to design now, with the lifecycle fresh, than to retrofit. Rejected, with the cost recorded above.
- **The tracking reference left out of `ShipmentDispatched`:** a notification would then need a read endpoint of Fulfillment, an internal API this phase does not have. Rejected.
- **A consecutive `fulfillmentVersion` (versions only for evented changes):** the version is also the HTTP `ETag`, and it must change with every representation change. Two counters would double the concept. Rejected.
- **One consumer group for several purposes on `order.events`:** ADR-023 section 2 names groups by purpose, and a shared group would mix dead-letter and replay procedures. Rejected, as in ADR-036.

# Fulfillment Integration Events

These are the integration events the Fulfillment service publishes, and the Order events it consumes. The conventions (envelope, topics, versioning, consumer obligations) are in [README.md](README.md).

- **Status:** designed and accepted with [ADR-039](../decisions/ADR-039-fulfillment-integration-events.md) (2026-12-05, Phase 9). **Published since Phase 9 M4** (the outbox relay and the consumer are implemented; the service is complete). Operations: [FULFILLMENT_OPERATIONS.md](../operations/FULFILLMENT_OPERATIONS.md).
- **Design:** [PHASE_9_FULFILLMENT.md](../architecture/PHASE_9_FULFILLMENT.md). **Facts:** [ADR-037](../decisions/ADR-037-fulfillment-service-design.md) and [ADR-038](../decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md).
- **Schemas and golden samples** (`schemas/fulfillment/<EventType>.v1.schema.json` and `samples/<EventType>.v1.json`, and the contract tests that enforce them) are committed, and enforced by `tests/Fulfillment/EnterpriseCommerce.Fulfillment.UnitTests/Infrastructure/IntegrationEventContractTests.cs`.

## Topic

| Property | Value |
|---|---|
| Topic | `fulfillment.events` |
| Producer | `fulfillment` |
| Message key | The selling merchant's tenant ID (lowercase GUID, `D` format) |
| `aggregateId` | The fulfillment's ID |
| Ordering | **Per fulfillment**, in commit order. Not across the fulfillments of one merchant (ADR-039 section 2). |
| Delivery | At least once, through the transactional outbox, asynchronously after the commit |
| Local and CI | 3 partitions, replication factor 1, `cleanup.policy=delete`, 7 days ([topics.txt](../../deploy/docker/kafka/topics.txt)). Production values are set in the deployment phase. |

**Ordering.** Every change locks the fulfillment row before it writes its outbox rows, so one fulfillment's facts reach the merchant's partition in commit order. `fulfillmentVersion` increases with **every change** of the fulfillment, including changes that publish nothing (a start, a packing, a shipment registration, a tracking update). **A consumer sees gaps in `fulfillmentVersion`, never a guarantee of consecutive values.** It may use the value to ignore an older state.

## Events

| Event | Version | Emitted when |
|---|---|---|
| [`FulfillmentCreated`](#fulfillmentcreated-v1) | 1 | The fulfillment is created, `Pending`: from a confirmed order and its snapshot (ADR-038) |
| [`ShipmentDispatched`](#shipmentdispatched-v1) | 1 | `Packed` → `Shipped`: the merchant dispatched the registered shipment |
| [`FulfillmentDelivered`](#fulfillmentdelivered-v1) | 1 | `Shipped` → `Delivered`: the merchant confirmed the delivery |
| [`FulfillmentCancelled`](#fulfillmentcancelled-v1) | 1 | `Pending`, `Preparing` or `Packed` → `Cancelled`: Order closed the order before dispatch |

- **Every event is published in version 1 only** (`publishedVersions: [1]`).
- **Nothing else is published.** Preparing, packing, shipment drafts, tracking updates and the intervention flag have no consumer (ADR-039 section 1).
- **Each event is emitted at most once per fulfillment.** A repeated command, a repeated or late closure, a redelivered Order event and an idempotent no-op emit nothing.
- **Notification is the consumer** of `ShipmentDispatched`, `FulfillmentDelivered` and `FulfillmentCancelled` since Phase 10 (`notification.fulfillments`, [below](#notification-consumer-notificationfulfillments)).

**Never in a message** (ADR-023 section 4, ADR-039 section 1):

- the customer subject
- the merchant's note, and any user or actor subject
- line contents, prices and addresses
- idempotency data, tokens and secrets

**The carrier name and the tracking reference** are in `ShipmentDispatched`, because a customer notification needs them. They are merchant-entered business references. A tracking reference is not proof of delivery.

**Metadata:**

| Cause | `correlationId` | `causationId` |
|---|---|---|
| The intake creating the fulfillment (`FulfillmentCreated`) | The consumed `OrderConfirmed`'s `correlationId` (stored in the intake) | The consumed `OrderConfirmed`'s `eventId` |
| A consumed `OrderCancelled` or `OrderExpired` (`FulfillmentCancelled`) | The consumed message's `correlationId` | The consumed message's `eventId` |
| A merchant request (`ShipmentDispatched`, `FulfillmentDelivered`) | The request's `X-Correlation-ID` | The same |

## Common payload

Every payload carries these properties; the event-specific ones follow.

| Property | Meaning |
|---|---|
| `orderId` | The order (Order's ID) |
| `orderNumber` | `EC-` followed by 10 digits |
| `status` | The fulfillment's status after the fact. An **open set:** `Pending`, `Preparing`, `Packed`, `Shipped`, `Delivered`, `Cancelled`. Each event states one value (below). |
| `fulfillmentVersion` | The fulfillment's version after the fact |

## FulfillmentCreated v1

**Semantics.** A fulfillment exists for a confirmed order, with its lines copied from Order. It is `Pending`. It is emitted once per order.

| Property | Meaning |
|---|---|
| common | `status` is `Pending` |
| `lineCount` | 1 to 50 |

## ShipmentDispatched v1

**Semantics.** The merchant dispatched the order's shipment. The values are those registered at dispatch.

| Property | Meaning |
|---|---|
| common | `status` is `Shipped` |
| `providerKind` | Open set: `Manual` |
| `carrierName` | 1 to 100 characters, merchant-entered |
| `trackingReference` | `A-Z a-z 0-9 -`, 1 to 64, or `null`. Optional for the merchant, so the property is always present and may be `null`. |
| `dispatchedAtUtc` | Fulfillment's database time of the dispatch |

## FulfillmentDelivered v1

**Semantics.** The merchant confirmed the delivery. It is **the merchant's claim** (ADR-037 section 5), not a carrier's or a customer's confirmation. The fulfillment is terminal.

| Property | Meaning |
|---|---|
| common | `status` is `Delivered` |
| `deliveredAtUtc` | Fulfillment's database time of the confirmation |

## FulfillmentCancelled v1

**Semantics.** Order closed the order before the goods were dispatched, so the fulfillment ended. It is terminal. A closure **after** dispatch changes nothing and publishes nothing (the intervention flag, ADR-037 section 6).

| Property | Meaning |
|---|---|
| common | `status` is `Cancelled` |
| `reason` | Open set: `OrderCancelled`, `OrderExpired` (the closing Order event's type) |

Order emits no closure after `OrderConfirmed` today (ADR-038 section 5), so this event is **defensive: it cannot occur until a workflow that cancels a confirmed order exists.**

## Unknown open-set values (consumer obligations)

`status`, `providerKind` and `reason` are open sets (ADR-023 section 3). A consumer that meets an unknown value keeps the raw value and processes the message. It fails closed, logs a Warning, and neither retries nor dead-letters the message.

## Evolution

- **Within version 1, only optional properties are added.**
- **A breaking change** publishes version 2 next to version 1 with the same `eventId`, until the documented consumers have migrated.
- **Every published sample stays valid.** The contract tests (modeled on Order's `IntegrationEventContractTests`) enforce this:
  - the exporter's schema of each contract type against the committed schema
  - the samples' round trip
  - the mapper's conformance with the samples

## Consumed events

Fulfillment applies ADR-023 section 7 through the inbox consumer of `EnterpriseCommerce.BuildingBlocks.Messaging` (ADR-033 section 4, ADR-036 section 4), as a consumer of its own profile (ADR-039 section 4).

| Property | Value |
|---|---|
| Consumer group | `fulfillment.orders` |
| Topic | `order.events` ([ORDER_EVENTS.md](ORDER_EVENTS.md)) |
| Dead-letter topic | `fulfillment.orders.dlt` (3 partitions, replication factor 1, 14 days locally) |
| Supported | `OrderConfirmed` v1, `OrderCancelled` v1, `OrderExpired` v1 (`S = {1}`, preferred `p = 1`) |
| Not supported | `OrderAwaitingPayment`. It is acknowledged without a processed-event record and logged at Debug. |
| Settings | `Fulfillment:Consumer` |
| Processed-event records | `ProcessedEvents` (`Consumer`, `EventId`), kept 30 days (never fewer than 8) |

**The effect of `OrderConfirmed`,** in the transaction of its record (ADR-038 section 3). `OrderConfirmed` carries no lines and no subject, so it creates **an intake, not a fulfillment:**

| The order's intake is | Effect |
|---|---|
| None | An `AwaitingSnapshot` intake is recorded. The worker then fetches Order's fulfillment snapshot and creates the fulfillment, with `FulfillmentCreated`. |
| `Closed` (a closure arrived first) | No effect |
| `AwaitingSnapshot`, `Fulfilled`, `Rejected` | No effect |
| Another tenant's | No effect, logged at Warning. The record is still written. |

**The effect of `OrderCancelled` and `OrderExpired`** (a closure), in the transaction of its record (ADR-038 section 6):

| The order's intake is | Effect |
|---|---|
| None | A `Closed` intake is recorded (the tombstone). A later `OrderConfirmed` is a no-op. |
| `AwaitingSnapshot` | `Closed`. A snapshot already fetched is discarded. |
| `Fulfilled`, the fulfillment `Pending`, `Preparing` or `Packed` | `Cancelled`, emitting `FulfillmentCancelled` |
| `Fulfilled`, the fulfillment `Shipped` or `Delivered` | No status change. The fulfillment is flagged `InterventionRequired`, a history row is written, and a metric and a Warning record it. No event. |
| `Fulfilled` with the fulfillment already `Cancelled`, or `Closed`, or `Rejected` | No effect. The record is still written. |
| Another tenant's | No effect, logged at Warning. The record is still written. |

**Message outcomes** (ADR-033 sections 4 and 5):

- An applied message writes its processed-event record.
- A duplicate, a not-selected version and an unsupported type or version are acknowledged without a record.
- A message that fails the envelope or payload schema, a header disagreeing with the body, or an `eventVersion` missing from `publishedVersions` is dead-lettered at once.
- A deterministic processing failure is dead-lettered after 5 attempts, with `dlt-reason: processing-failed`.
- A transient database failure blocks the partition and is retried, never dead-lettered.

**Kafka is a prerequisite of creating fulfillments only.** Order's confirmation, Payment and Inventory never wait for it.

## Notification consumer (`notification.fulfillments`)

Notification (Phase 10, [ADR-044](../decisions/ADR-044-notification-event-subscriptions.md)) is a consumer of this topic. Fulfillment does not know it and nothing in these contracts changed for it.

| Property | Value |
|---|---|
| Consumer group | `notification.fulfillments` |
| Topic | `fulfillment.events` |
| Dead-letter topic | `notification.fulfillments.dlt` (3 partitions, replication factor 1, 14 days locally) |
| Handled | `ShipmentDispatched` v1 (the `shipment-dispatched` email, with the carrier and the tracking reference when present), `FulfillmentDelivered` v1 (`order-delivered`), `FulfillmentCancelled` v1 (`fulfillment-cancelled`, defensive) |
| Not handled | `FulfillmentCreated`. It is acknowledged without a processed-event record. |
| Settings | `Notification:FulfillmentConsumer` |

A fact older than `Notification:Consumers:MaxFactAge` (72 hours by default) is recorded as `Suppressed` (`stale-fact`) and never emailed, so a replay of this topic sends nothing. The recipient is resolved at send time; no event carries an address or a subject.

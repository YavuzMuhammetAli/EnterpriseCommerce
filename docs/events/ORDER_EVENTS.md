# Order Integration Events

These are the integration events the Order service publishes, and the Inventory events it consumes. The conventions (envelope, topics, versioning, consumer obligations) are in [README.md](README.md).

- **Status:** accepted with [ADR-033](../decisions/ADR-033-order-integration-events-and-the-inbox-consumer.md), and published since Phase 7 (2026-11-28).
  - No consumer exists yet. Payment (Phase 8) is the intended one.
  - Order itself is the platform's **first consumer**. It reads `ReservationExpired` from `inventory.events` (section [Consumed events](#consumed-events)).
- **Design:** [PHASE_7_ORDER.md](../architecture/PHASE_7_ORDER.md). **Facts:** [ADR-031](../decisions/ADR-031-order-service-and-checkout-saga.md).

## Topic

| Property | Value |
|---|---|
| Topic | `order.events` |
| Producer | `order` |
| Message key | The selling merchant's tenant ID (lowercase GUID, `D` format) |
| Ordering | **Per order**, in commit order. Not across the orders of one merchant (ADR-033 section 2). |
| Delivery | At least once, through the transactional outbox, asynchronously after the commit |
| Local and CI | 3 partitions, replication factor 1, `cleanup.policy=delete`, 7 days ([topics.txt](../../deploy/docker/kafka/topics.txt)). Production values are set in the deployment phase. |

**Ordering.** Every transition locks the order row before it writes its outbox rows, so one order's facts reach the merchant's partition in commit order. `orderVersion` increases with every transition, which lets a consumer verify that order or ignore an older state.

## Events

| Event | Version | Emitted when |
|---|---|---|
| [`OrderAwaitingPayment`](#orderawaitingpayment-v1) | 1 | `Pending` → `AwaitingPayment`: every line's stock is reserved until `paymentDueAtUtc` |
| [`OrderCancelled`](#ordercancelled-and-orderexpired-v1) | 1 | `AwaitingPayment` → `Cancelled`: the customer cancelled |
| [`OrderExpired`](#ordercancelled-and-orderexpired-v1) | 1 | `AwaitingPayment` → `Expired`: the payment window ended, or the reservation expired |

- **Every event is published in version 1 only** (`publishedVersions: [1]`).
- **Nothing else is published.** No event exists for a `Pending` order or a failed checkout: no consumer needs them (ADR-033 section 1). `OrderConfirmed` comes with Payment (Phase 8).
- **Idempotent replays and refused requests emit nothing.** That covers a repeated checkout with the same key, a repeated cancellation, a late Inventory event, a saga step that is repeated, and every refused checkout.

**Never in a message** (ADR-023 section 4):

- the customer subject, or any other actor or client
- the cart, the line contents and any address
- idempotency keys and request fingerprints
- the Inventory reservation ID
- tokens and secrets

**Metadata:**

| Cause | `correlationId` | `causationId` |
|---|---|---|
| A customer request (checkout, cancellation) | The request's `X-Correlation-ID` | The same |
| The saga worker (a deadline, a retried step) | The order's checkout correlation ID | The same |
| A consumed `ReservationExpired` | The consumed message's `correlationId` | The consumed message's `eventId` |

## OrderAwaitingPayment v1

**Semantics.** The order's stock is reserved, and it waits for a payment result until `paymentDueAtUtc`. This is the fact Payment needs before it collects. It is emitted once per order.

Schema: [schemas/order/OrderAwaitingPayment.v1.schema.json](schemas/order/OrderAwaitingPayment.v1.schema.json). Sample: [samples/OrderAwaitingPayment.v1.json](schemas/order/samples/OrderAwaitingPayment.v1.json).

| Property | Meaning |
|---|---|
| `orderNumber` | The unique, human-readable number: `EC-` followed by 10 digits |
| `status` | Open set: `AwaitingPayment` for this event |
| `total` | `{ amount, currency }`: the sum of the line totals, exact to 2 decimals. There is no tax, shipping or discount. |
| `lineCount` | 1 to 50 |
| `paymentDueAtUtc` | The reservation's expiry, in Inventory's database time. After it, the order expires. |
| `orderVersion` | The order's version after the fact |

## OrderCancelled and OrderExpired v1

**Semantics.** The order closed before a payment result, and payment must no longer be collected. Both are terminal, and they are emitted once per order.

- **`OrderCancelled`:** the customer cancelled while the order awaited payment. Its reservation is released asynchronously, and the event does not wait for that.
- **`OrderExpired`:** the payment window ended, or Inventory expired the reservation first.

The two share one payload shape. Schemas: [OrderCancelled](schemas/order/OrderCancelled.v1.schema.json) and [OrderExpired](schemas/order/OrderExpired.v1.schema.json), each with a golden sample under [samples/](schemas/order/samples/).

| Property | Meaning |
|---|---|
| `orderNumber` | As above |
| `status` | Open set: `Cancelled` or `Expired` |
| `reason` | Open set: `CustomerRequested` (cancelled); `PaymentWindowElapsed` or `ReservationExpired` (expired) |
| `orderVersion` | The order's version after the fact |

## Unknown open-set values (consumer obligations)

`status` and `reason` are open sets (ADR-023 section 3). A consumer that meets an unknown value keeps the raw value and processes the message. It fails closed, logs a Warning, and neither retries nor dead-letters the message.

## Evolution

- **Within version 1, only optional properties are added.**
- **A breaking change** publishes version 2 next to version 1 with the same `eventId`, until the documented consumers have migrated.
- **Every published sample stays valid.** The contract tests in `tests/Order/EnterpriseCommerce.Order.UnitTests/Infrastructure/IntegrationEventContractTests.cs` enforce this:
  - the exporter's schema of each contract type against the committed schema
  - the samples' round trip
  - the mapper's conformance with the samples

## Consumed events

Order is the first consumer of the platform. It applies ADR-023 section 7 through the inbox consumer of `EnterpriseCommerce.BuildingBlocks.Messaging` (ADR-033 sections 4 to 6).

| Property | Value |
|---|---|
| Consumer group | `order.inventory-reservations` |
| Topic | `inventory.events` ([INVENTORY_EVENTS.md](INVENTORY_EVENTS.md)) |
| Dead-letter topic | `order.inventory-reservations.dlt` (3 partitions, replication factor 1, 14 days locally) |
| Supported | `ReservationExpired` v1 (`S = {1}`, preferred `p = 1`) |
| Not supported | Every other Inventory event type. It is acknowledged without a processed-event record and logged at Debug. |
| Processed-event records | `ProcessedEvents` (`Consumer`, `EventId`), kept 30 days (never fewer than 8) |

**The effect of `ReservationExpired`, in the transaction of its record:**

- The order is found by the envelope's `tenantId` and the payload's `reference` (`order-{orderId}`).
- It is checked against the recorded reservation ID (`aggregateId`) once one is known. A mismatch is a no-op, and a Warning is logged.

| The order is | Effect |
|---|---|
| `AwaitingPayment` | `Expired` (`ReservationExpired`), emitting `OrderExpired`. The saga completes. |
| `Pending`, the reservation not recorded yet | `CheckoutFailed` (`ReservationExpired`). The reservation is recorded as expired, and the saga completes. |
| `Cancelled`, its release still pending | The saga completes: the reservation has ended. |
| Terminal and settled, unknown, or another tenant's | No effect. The record is still written, because the fact was applied. |

- **`status` is informational.** The event type states the expiry. An unknown value is logged at Warning and counted, and it never changes the effect.
- **Kafka is not a prerequisite.** The saga reconciles expiry by its own deadline (ADR-031 section 6). The event only makes it sooner.

**Message outcomes** (ADR-033 sections 4 and 5):

- An applied message writes its processed-event record.
- A duplicate, a not-selected version and an unsupported type or version are acknowledged without a record.
- A message that fails the envelope or payload schema, a header disagreeing with the body, or an `eventVersion` missing from `publishedVersions` is dead-lettered at once.
- A deterministic processing failure is dead-lettered after 5 attempts, with `dlt-reason: processing-failed`.
- A transient database failure blocks the partition and is retried, never dead-lettered.

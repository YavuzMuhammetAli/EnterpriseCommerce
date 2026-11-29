# ADR-036: Payment Events, OrderConfirmed, and Multiple Inbox Consumers per Service

- **Status:** Accepted (2026-11-29, by the project owner, with the Phase 8 plan)
- **Date:** 2026-11-29
- **Phase:** 8 (Payment)
- **Related:**
  - [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md): the envelope, versioning, the outbox and the consumer rules
  - [ADR-028](ADR-028-inventory-integration-events-and-shared-outbox-building-block.md): the shared building block, and per-aggregate ordering
  - [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md): Order's events and the inbox consumer
  - [ADR-034](ADR-034-payment-service-design.md) and [ADR-035](ADR-035-checkout-payment-and-order-confirmation.md): the facts these events state
- **Amends:**
  - ADR-023 section 2, the ordering guarantee, **for the Payment producer only**: per payment (section 2 below)
  - ADR-033 section 4: the inbox consumer can now be registered **once per profile**, so a service may run several consumers (section 4 below)
  - ADR-033 section 1: Order publishes `OrderConfirmed` v1 as well
- **Contracts:** [PAYMENT_EVENTS.md](../events/PAYMENT_EVENTS.md) and [ORDER_EVENTS.md](../events/ORDER_EVENTS.md).

## Context

- **Order needs Payment's results,** and Payment needs Order's closures and confirmations (ADR-035 sections 4 to 6).
- **The inbox block registers one consumer per service.** `AddSqlServerInboxConsumer` binds a single options instance, state, health check and hosted consumer, and every handler of the context. Order already consumes `inventory.events`, and it must now consume `payment.events` too.
- **Customer subjects stay out of events** unless an accepted contract needs them (ADR-023 section 4). Payment's events need none: Order matches results by order and payment IDs.

## Decision

### 1. Payment's events

- **Topic `payment.events`, producer `payment`.**
  - The key is the merchant's tenant ID (ADR-023 section 2), and `aggregateId` is the payment ID.
  - Locally and in CI: 3 partitions, replication factor 1, 7 days.
- **Two events, both version 1 with `publishedVersions: [1]`:**

  | Event | Emitted when | Payload |
  |---|---|---|
  | `PaymentSucceeded` | → `Succeeded` | `orderId`, `orderNumber`, `amount {amount, currency}`, `succeededAtUtc`, `paymentVersion` |
  | `PaymentFailed` | → `Failed` | `orderId`, `orderNumber`, `reason` (open set: `Declined`, `PaymentWindowElapsed`, `OrderClosed`), `paymentVersion` |

- **No other event.** Each candidate has no consumer:
  - `PaymentInitiated`: Order learns the payment ID from its own create call.
  - An "unresolved" event: Order's deadline covers ambiguity.
  - Refund events: Order's status never depends on a refund (ADR-035 section 6).

  They arrive with the first consumer that needs them, such as Notification.
- **Never in a message:**
  - the customer subject
  - the payment method token
  - idempotency keys and fingerprints
  - provider references
  - tokens

### 2. Ordering for Payment (amends ADR-023 section 2 for Payment)

- **Per payment, in commit order.** Every transition locks the payment row before it inserts outbox rows, and the relay publishes in `Sequence` order. `paymentVersion` lets a consumer verify that order.
- **Across a merchant's payments, order is not guaranteed.**

### 3. `OrderConfirmed` v1 on `order.events`

- **Emitted** at `AwaitingPayment` → `Confirmed` (ADR-035 section 5).
- **Payload:** `orderNumber`, `status`, `total {amount, currency}`, `paymentId`, `confirmedAtUtc` and `orderVersion`.
  - `paymentId` is an opaque identifier owned by Payment. It is not sensitive.
- **Its consumers:**
  - Payment records the order's outcome (`OrderOutcome = Confirmed`). Its health check reports succeeded payments that never learn an outcome.
  - Fulfillment and Notification will be its later consumers (ADR-013 rule 4).

### 4. Multiple inbox consumers per service (amends ADR-033 section 4)

- **`AddSqlServerInboxConsumer<TContext>(configuration, profile)` may be called once per profile.** Each registration is keyed by the profile's consumer section and has its own:
  - options (named options)
  - state, health check and metrics (the profile's meter)
  - hosted Kafka consumer
- **Handlers are registered per profile:** `AddInboxEventHandler<TContext, THandler>(profile)`, a keyed service. A handler belongs to exactly one consumer. The startup declaration check runs per consumer.
- **The rest of the block is shared and unchanged:**
  - the store and its `ProcessedEvents` table, whose key (`Consumer`, `EventId`) already separates consumer groups
  - the envelope reader, the version selector and the dead-letter rules
- **Order's existing consumer `order.inventory-reservations` keeps its behaviour, settings section, group, topic and health endpoint.** `/health/consumer` aggregates every consumer of the service.

### 5. The new consumers

| Group | Topic | Dead-letter topic | Supported (`S = {1}`, `p = 1`) | Settings section |
|---|---|---|---|---|
| `order.payments` | `payment.events` | `order.payments.dlt` | `PaymentSucceeded`, `PaymentFailed` | `Order:PaymentConsumer` |
| `payment.orders` | `order.events` | `payment.orders.dlt` | `OrderCancelled`, `OrderExpired`, `OrderConfirmed` | `Payment:Consumer` |

- **Unsupported types are acknowledged without a record,** as ADR-033 section 4 states. `payment.orders` does not handle `OrderAwaitingPayment`: Payment learns of payable orders from Order's create call.
- **Dead-letter topics:** 3 partitions, replication factor 1, 14 days locally.
- **The effects** are in ADR-035 sections 4 to 7 and in the contracts. Each is scoped to the envelope's `tenantId`: another tenant's or an unknown order is a recorded no-op.
- **Kafka is never a prerequisite for safety:**
  - Order's deadline ends every order.
  - Payment's `payBy` stops every charge.
  - A closure that arrives late still leads to the refund.

  Kafka is a prerequisite of confirmation only (ADR-035 section 8).

## Consequences

- **Positive:**
  - Order and Payment exchange facts only through versioned, outbox-published events and their inboxes.
  - No subject or payment detail crosses the broker.
- **Positive:**
  - A service can consume several topics without a second consumer implementation.
  - The change to the block is technical and keyed by configuration; no business type enters it.
- **Negative:**
  - A change to the block affects three consumers in two services, and every one of them runs in CI.
  - Two more topics and two more dead-letter topics need monitoring.

## Alternatives considered

- **One Order consumer group subscribed to both topics:** this keeps the block unchanged, but the group's name, dead-letter topic and replay commands would mix two purposes (ADR-023 section 2 names groups by purpose). Rejected.
- **Refund, initiated and unresolved events now:** they would be published for nobody (ADR-033's rule). Rejected until a consumer needs them.
- **Order polling Payment's status instead of consuming events:** it adds an internal read, a second result path, and polling load. Events are the accepted asynchronous channel (ADR-005). Rejected.
- **The customer subject in `PaymentSucceeded`:** no consumer needs it, and ADR-023 section 4 excludes it. Rejected.

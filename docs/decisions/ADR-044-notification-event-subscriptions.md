# ADR-044: Notification Event Subscriptions

- **Status:** Accepted (2026-12-11, by the project owner, with the Phase 10 plan)
- **Date:** 2026-12-11
- **Phase:** 10 (Notification)
- **Related:**
  - [ADR-013](ADR-013-saga-based-workflow-coordination.md): rule 4 (`OrderConfirmed` is published only after the checkout completed)
  - [ADR-014](ADR-014-logical-tenant-isolation.md): a tenant ID is validated and never proof
  - [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md): section 7, the consumer rules, including open-set values and side effects of old facts
  - [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md) and [ADR-036](ADR-036-payment-events-and-multiple-inbox-consumers.md): the inbox consumer block and several consumers per service
  - [ADR-035](ADR-035-checkout-payment-and-order-confirmation.md): section 6 (a late payment success is refunded) and the decline path
  - [ADR-039](ADR-039-fulfillment-integration-events.md): Fulfillment's events and its consumer
  - [ADR-040](ADR-040-notification-service-design.md): the notification lifecycle. [ADR-043](ADR-043-notification-recipient-resolution.md): how recipients are resolved
- **Contracts read:** [ORDER_EVENTS.md](../events/ORDER_EVENTS.md), [PAYMENT_EVENTS.md](../events/PAYMENT_EVENTS.md), [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md). No event contract changes.
- **Design and evidence:** [PHASE_10_NOTIFICATION.md](../architecture/PHASE_10_NOTIFICATION.md).

## Context

- **Notification is the expected consumer** of the order, payment and fulfillment facts (FULFILLMENT_EVENTS.md names it).
- **Facts that exist, and facts that do not.**
  - `OrderConfirmed` carries no subject. No Order event exists for `CheckoutFailed` or for a declined payment: the only decline signal is `PaymentFailed` with reason `Declined`.
  - `PaymentSucceeded` may be followed by a refund (ADR-035 section 6), and **no refund event exists.**
  - `ShipmentDispatched` carries `carrierName` and a nullable `trackingReference`. `FulfillmentDelivered` is the merchant's claim. `FulfillmentCancelled` cannot occur today (ADR-038 section 5).
  - `OrderCancelled` is customer-initiated only.
- **Old facts must not trigger side effects by default** (ADR-023 section 7; docs/events README, "Side effects of old facts"). A replay, a dead-letter redrive or an offset reset can deliver facts months old.
- **Consumers run inside a transaction** with their processed-event record (ADR-033 section 4). An HTTP or SMTP call there would hold the partition and a database transaction.

## Decision

### 1. The three consumers

One consumer profile per source topic, each on `NotificationDbContext`, each with its own dead-letter topic `<group>.dlt` (14 days, as the other dead-letter topics) added to `deploy/docker/kafka/topics.txt`.

| Group | Topic | Dead-letter topic | Handled events | Settings section |
|---|---|---|---|---|
| `notification.orders` | `order.events` | `notification.orders.dlt` | `OrderConfirmed`, `OrderExpired` | `Notification:OrderConsumer` |
| `notification.payments` | `payment.events` | `notification.payments.dlt` | `PaymentFailed` | `Notification:PaymentConsumer` |
| `notification.fulfillments` | `fulfillment.events` | `notification.fulfillments.dlt` | `ShipmentDispatched`, `FulfillmentDelivered`, `FulfillmentCancelled` | `Notification:FulfillmentConsumer` |

- **Versions:** the supported set is `S = {1}` and the preferred version is `p = 1` for every handled event.
- **Not handled** (acknowledged without a record, as an event type the consumer never handles): `OrderAwaitingPayment`, `OrderCancelled`, `PaymentSucceeded`, `FulfillmentCreated`.
- **`KafkaOptions` are bound explicitly** in Notification's dependency injection. A service that only consumes would otherwise have its consumer silently disabled (a gotcha found in the Phase 10 discovery).
- The consumers are registered with `AddInboxEventHandler` and `AddSqlServerInboxConsumer`, once per profile (ADR-036 section 4). `/health/consumer` reports each profile.

### 2. The notification matrix

| Event (topic, group) | Recipient | Template | Category and policy |
|---|---|---|---|
| `OrderConfirmed` (`order.events`, `notification.orders`) | The customer: Order's context, then Identity's address | `order-confirmed` (it also serves as the payment receipt) | `OrderUpdates`, mandatory |
| `OrderConfirmed` (same consumer) | The tenant's active Owners and Admins: Tenant & Merchant's list, then Identity's address | `merchant-order-received` | `MerchantOrderActivity`, optional, on by default |
| `OrderExpired` | The customer | `order-expired` | `OrderUpdates`, mandatory |
| `PaymentFailed` with `Declined` (`payment.events`, `notification.payments`) | The customer | `payment-declined` | `OrderUpdates`, mandatory |
| `ShipmentDispatched` (`fulfillment.events`, `notification.fulfillments`) | The customer | `shipment-dispatched` | `OrderUpdates`, mandatory |
| `FulfillmentDelivered` | The customer | `order-delivered` ("the merchant reports delivery") | `OrderUpdates`, mandatory |
| `FulfillmentCancelled` | The customer | `fulfillment-cancelled` | Defensive, mandatory |

- **Security emails** do not come from events (ADR-042): `account-confirmation` and `password-reset`, category `Security`, mandatory.
- **Keys** follow ADR-040 section 7: `{template}:{orderId}` for the customer, `merchant-order-received:{orderId}:{subject}` for each merchant child, with a parent row `merchant-order-received:{orderId}` for the fan-out.
- **The order ID** is the envelope's `aggregateId` for Order's events and the payload's `orderId` for Payment's and Fulfillment's events.
- **`ShipmentDispatched`'s tracking reference** is rendered only when present. It is a reference the merchant entered, not proof of delivery. `order-delivered` says that the merchant reports the delivery.

### 3. Deliberately not sent

| Event or value | Why |
|---|---|
| `PaymentSucceeded` | **`OrderConfirmed` is the authoritative success.** ADR-013 rule 4 publishes it only after the checkout completed. A payment can succeed and then be refunded when the order already closed (ADR-035 section 6), so a "payment received" email could contradict the order's outcome. No refund event exists to correct it. |
| `PaymentFailed` with `PaymentWindowElapsed` or `OrderClosed` | The order expired or closed, and `OrderExpired` already covers the customer. A second email would duplicate it. |
| `PaymentFailed` with an unknown reason | Open-set values **fail closed** (section 5). |
| `OrderCancelled` | The customer cancels in the same session and sees the result. No email adds information. |
| `OrderAwaitingPayment` | An intermediate state of the checkout. |
| `FulfillmentCreated` | An internal step. The customer hears at dispatch. |
| `TenantCreated` and Inventory events | No notification is defined for them. |

### 4. The stale-fact rule

If the envelope's `occurredAtUtc` is **older than `Notification:Consumers:MaxFactAge`** (default **72 hours**) when the consumer applies it, the notification is staged as `Suppressed` with the code `stale-fact`, and never sent. A replayed or redriven old fact therefore produces a record of the decision and no email. This satisfies ADR-023 section 7.
### 5. Open-set and unsupported values

- `PaymentFailed.reason`, `ShipmentDispatched.providerKind`, `status` and the other open sets: an unknown value is logged at **Warning** with the event ID, the property and the value, counted in a metric, and **produces no email**. The message is not retried and not dead-lettered (ADR-023 section 7). An upgraded consumer re-reads the stored facts only through the designed replay.
- A known event type with an unsupported version is acknowledged and logged (the block's rule).
- **Schema-invalid messages** go to the dead-letter topic. A tenant ID that is missing where required is invalid.

### 6. What a consumer's effect may do

- **It only stages rows.** Inside the block's transaction it validates the envelope and the payload (the `tenantId`, and the order ID from `aggregateId` or the payload) and inserts `Notification` rows, or `Suppressed` ones, with the key and the source event ID. The block commits them with the processed-event record.
- **It never calls HTTP or SMTP.** Resolution, rendering and sending are the worker's (ADR-040 section 4).
- **A duplicate** is deduplicated twice: by the processed-event record and by the notification's unique key. A key conflict on insert is a no-op, so a fact that is applied again after its record was purged still creates no second email while the notification's row exists.
- **Correlation** is kept from the envelope, and **the causation is the event's `eventId`.**
- **A merchant fan-out parent** is staged as one row. The recipients are resolved later by the worker (ADR-040 section 7).

### 7. Ordering across topics is not assumed

- Within one topic, a fact's partition order holds (the key is the tenant ID). **Across topics there is no order.** The shipped email can be staged before the confirmation email, or after an unexpected redelivery.
- Each notification is **independent**: no handler reads another notification's state, so no order is needed. The cost is that a customer may receive two emails of one order in an unusual order. The template wording does not claim a sequence.

## Consequences

- **Positive:**
  - The matrix covers real facts only, and each email is idempotent by its key.
  - A replay cannot spam customers.
  - Consumers stay small and fast, and a provider or resolution outage never blocks a partition.
- **Negative:**
  - A customer receives no email for a successful payment that is followed by an expiry, a declined payment with an unknown reason, a cancellation, or a refund. Refund emails need refund events (deferred).
  - Facts older than 72 hours are never notified, even when the fact was merely delayed.
  - Notification's emails depend on the events' open sets: a new reason needs a new decision.

## Alternatives considered

- **Send a `PaymentSucceeded` email:** it could contradict the order (see section 3). Rejected.
- **Email for `OrderCancelled`:** the customer already knows. Deferred; a cancellation by a future workflow needs its own design.
- **Call Order, Identity or SMTP inside the consumer:** it holds the partition and a transaction and couples consumption to outages. Rejected.
- **Treat an unknown `PaymentFailed` reason as a decline:** it could tell a customer that their card was declined when the order expired. Rejected (fail closed).
- **No stale-fact rule, relying on retention (7 days) alone:** a redrive of the 14-day dead-letter topic could email facts a week old. Rejected.
- **One consumer for all three topics:** the building block gives one topic per profile (ADR-036 section 4). Rejected.

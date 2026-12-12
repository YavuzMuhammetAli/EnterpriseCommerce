# Payment Integration Events

These are the integration events the Payment service publishes, and the Order events it consumes. The conventions (envelope, topics, versioning, consumer obligations) are in [README.md](README.md).

- **Status:** accepted with [ADR-036](../decisions/ADR-036-payment-events-and-multiple-inbox-consumers.md), and published since Phase 8 (2026-11-29). Order (`order.payments`) and, since Phase 10, Notification (`notification.payments`, [below](#notification-consumer-notificationpayments)) are the consumers.
- **Design:** [PHASE_8_PAYMENT.md](../architecture/PHASE_8_PAYMENT.md). **Facts:** [ADR-034](../decisions/ADR-034-payment-service-design.md) and [ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md).

## Topic

| Property | Value |
|---|---|
| Topic | `payment.events` |
| Producer | `payment` |
| Message key | The selling merchant's tenant ID (lowercase GUID, `D` format) |
| Ordering | **Per payment**, in commit order. Not across the payments of one merchant (ADR-036 section 2). |
| Delivery | At least once, through the transactional outbox, asynchronously after the commit |
| Local and CI | 3 partitions, replication factor 1, `cleanup.policy=delete`, 7 days ([topics.txt](../../deploy/docker/kafka/topics.txt)). Production values are set in the deployment phase. |

## Events

| Event | Version | Emitted when |
|---|---|---|
| [`PaymentSucceeded`](#paymentsucceeded-v1) | 1 | The payment becomes `Succeeded`: the charge is collected |
| [`PaymentFailed`](#paymentfailed-v1) | 1 | The payment becomes `Failed`: nothing was charged |

- **Every event is published in version 1 only** (`publishedVersions: [1]`).
- **Nothing else is published.** Refunds, unresolved outcomes and initiations have no consumer yet (ADR-036 section 1).
- **Each event is emitted at most once per payment.** Replays, repeated creations, repeated provider answers and reconciliations that change nothing emit nothing.

**Never in a message:**

- the customer subject
- the payment method token
- idempotency keys and fingerprints
- provider references and provider codes
- tokens and secrets

**Metadata:**

| Cause | `correlationId` | `causationId` |
|---|---|---|
| The create request (the inline first charge) | The request's `X-Correlation-ID` (Order's checkout correlation) | The same |
| The worker (a poll, a reconciliation, `payBy`) | The payment's creation correlation ID | The same |
| A consumed Order event (a closure) | The consumed message's `correlationId` | The consumed message's `eventId` |

## PaymentSucceeded v1

**Semantics.** The (simulated) charge succeeded, and the amount is collected. Order may confirm the order if it still awaits this payment. If the order closed, Payment refunds.

Schema: [schemas/payment/PaymentSucceeded.v1.schema.json](schemas/payment/PaymentSucceeded.v1.schema.json). Sample: [samples/PaymentSucceeded.v1.json](schemas/payment/samples/PaymentSucceeded.v1.json).

| Property | Meaning |
|---|---|
| `orderId` | The order (Order's ID) |
| `orderNumber` | `EC-` and 10 digits |
| `amount` | `{ amount, currency }`: exactly the total Order stated |
| `succeededAtUtc` | Payment's database time of the success |
| `paymentVersion` | The payment's version after the fact |

## PaymentFailed v1

**Semantics.** The payment ended without a charge, and it is terminal.

Schema: [schemas/payment/PaymentFailed.v1.schema.json](schemas/payment/PaymentFailed.v1.schema.json). Sample: [samples/PaymentFailed.v1.json](schemas/payment/samples/PaymentFailed.v1.json).

| Property | Meaning |
|---|---|
| `orderId`, `orderNumber` | As above |
| `reason` | Open set:<br>- `Declined`: a definitive decline<br>- `PaymentWindowElapsed`: never sent before `payBy`, or definitively not found after it<br>- `OrderClosed`: the order closed before anything was sent |
| `paymentVersion` | The payment's version after the fact |

## Unknown open-set values (consumer obligations)

`reason` is an open set (ADR-023 section 3). A consumer that meets an unknown value keeps the raw value and processes the message. It fails closed, logs a Warning, and neither retries nor dead-letters the message. Order treats an unknown reason like any reason other than `Declined`: the order expires.

## Evolution

- **Within version 1, only optional properties are added.**
- **A breaking change** publishes version 2 next to version 1 with the same `eventId`.
- **Every published sample stays valid.** The contract tests in `tests/Payment/EnterpriseCommerce.Payment.UnitTests/Infrastructure/IntegrationEventContractTests.cs` enforce this.

## Consumed events

Payment applies ADR-023 section 7 through the inbox consumer of `EnterpriseCommerce.BuildingBlocks.Messaging` (ADR-033 section 4, ADR-036 section 4).

| Property | Value |
|---|---|
| Consumer group | `payment.orders` |
| Topic | `order.events` ([ORDER_EVENTS.md](ORDER_EVENTS.md)) |
| Dead-letter topic | `payment.orders.dlt` (3 partitions, replication factor 1, 14 days locally) |
| Supported | `OrderCancelled` v1, `OrderExpired` v1, `OrderConfirmed` v1 (`S = {1}`, `p = 1`) |
| Not supported | `OrderAwaitingPayment`. It is acknowledged without a processed-event record and logged at Debug. |
| Processed-event records | `ProcessedEvents` (`Consumer`, `EventId`), kept 30 days (never fewer than 8) |

**The effect of `OrderCancelled` and `OrderExpired`** (a closure), in the transaction of its record:

| The order's payment is | Effect |
|---|---|
| None yet | An `OrderClosures` row is recorded. A later create for the order answers `409 order-closed`. |
| `Initiated` (never sent) | `Failed` (`OrderClosed`), emitting `PaymentFailed` |
| `Processing`, `Unresolved` | `OrderOutcome = Closed`. Reconciliation continues, and a success becomes `RefundPending` at once. |
| `Succeeded` | `RefundPending`. The refund follows in the worker. |
| `Failed`, `RefundPending`, `Refunded`, or already closed | No effect. The record is still written. |
| Another tenant's | No effect, logged at Warning. The record is still written. |

**The effect of `OrderConfirmed`:** a `Succeeded` payment with the event's `paymentId` records `OrderOutcome = Confirmed`. Anything else, such as an unknown payment, another tenant, or a mismatching `paymentId`, is a recorded no-op, logged at Warning.

**Message outcomes** (ADR-033 sections 4 and 5):

- An applied message writes its processed-event record.
- A duplicate, a not-selected version and an unsupported type or version are acknowledged without a record.
- A message that fails the envelope or payload schema, a header disagreeing with the body, or an `eventVersion` missing from `publishedVersions` is dead-lettered at once.
- A deterministic processing failure is dead-lettered after 5 attempts, with `dlt-reason: processing-failed`.
- A transient database failure blocks the partition and is retried, never dead-lettered.

## Notification consumer (`notification.payments`)

Notification (Phase 10, [ADR-044](../decisions/ADR-044-notification-event-subscriptions.md)) consumes this topic. Payment's events did not change for it.

| Property | Value |
|---|---|
| Consumer group | `notification.payments` |
| Dead-letter topic | `notification.payments.dlt` (3 partitions, replication factor 1, 14 days locally) |
| Handled | `PaymentFailed` v1 with the reason `Declined` (the customer's `payment-declined` email) |
| Not handled | `PaymentSucceeded` (`OrderConfirmed` is the authoritative success, and a late success is refunded), `PaymentFailed` with `PaymentWindowElapsed` or `OrderClosed` (`OrderExpired` covers them), and `PaymentFailed` with an unknown reason (fails closed: a Warning and no email). They are acknowledged without an email. |
| Settings | `Notification:PaymentConsumer` |

A fact older than `Notification:Consumers:MaxFactAge` (72 hours by default) is recorded as `Suppressed` (`stale-fact`) and never emailed.

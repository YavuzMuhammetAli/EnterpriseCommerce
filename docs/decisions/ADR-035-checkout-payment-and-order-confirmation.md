# ADR-035: Checkout Payment and Order Confirmation

- **Status:** Accepted (2026-11-29, by the project owner, with the Phase 8 plan)
- **Date:** 2026-11-29
- **Phase:** 8 (Payment)
- **Related:**
  - [ADR-013](ADR-013-saga-based-workflow-coordination.md): checkout is orchestrated by Order; rule 4 governs `OrderConfirmed`
  - [ADR-026](ADR-026-inventory-service-design.md): commit, release and expiry of reservations
  - [ADR-031](ADR-031-order-service-and-checkout-saga.md): the order statuses and the checkout saga
  - [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md): Order's events and the inbox
  - [ADR-034](ADR-034-payment-service-design.md): the Payment service
  - [ADR-036](ADR-036-payment-events-and-multiple-inbox-consumers.md): the events this flow exchanges
- **Amends:**
  - ADR-031 section 2: two new transitions, `AwaitingPayment` → `CheckoutFailed` (`PaymentDeclined`) and `AwaitingPayment` → `Confirmed`
  - ADR-031 section 6: three new saga states
  - ADR-031 section 8: cancellation while a payment is in flight
  - ADR-031 section 9: Order now calls Payment
- **Resolves:** ADR-031 section 10 (the Phase 8 integration point).
- **Interprets:** ADR-013 rule 4. "Payment authorization (simulated) has succeeded" is met by a successful simulated **charge** (ADR-034 section 3, by owner decision).

## Context

- **Inventory expires a reservation by itself** at its `expiresAt` (15 minutes by default), and it has no extension. A committed reservation cannot be reversed.
- **A charge can succeed late:** after a timeout, after a delayed result, or after the order has closed. Compensation must therefore exist for a success that the order can no longer use.
- **ADR-031 section 10 left four points to Phase 8:**
  - how Payment learns of a payable order
  - how payment stops for a closed order
  - how a result reaches Order, with its idempotency
  - what happens to a result after the order closed

## Decision

### 1. The order of operations: charge first, then commit

- **Payment charges first.** Only after a charge succeeded does Order **commit** the reservation.
- **No commit ever happens without a successful charge.** Reversing a commit is impossible, so it is never needed.
- **The reverse is compensated.** A success that cannot be used, because the order closed or the commit was refused, is **refunded** by Payment (section 6).
- **No stock is held past Inventory's expiry.** The only way to keep stock for a late success would be an extension, and none exists. The refund is the safe strategy.

### 2. The customer requests the payment at Order

`POST /api/v1/orders/{orderId}/payment` (ORDER_API_CONTRACT.md section 6a), with `{ "paymentMethod": "<synthetic token>" }` and a storefront user token.

- **Ownership:** the order must be the caller's. Another customer's order answers `404`.
- **Payability:**
  - The order must be `AwaitingPayment`, otherwise `409 order-not-payable`.
  - The time must be before its `payBy`, otherwise `409 payment-window-elapsed`.
- **`payBy`** is `paymentDueAt` minus `Order:Checkout:PaymentSubmissionMargin`, 2 minutes by default. The margin leaves time for the result to arrive and the commit to happen before Inventory's expiry.
- **One payment per order. The order is the idempotency scope:**
  - A repeat with the same method answers the order in its current state.
  - Another method answers `409 payment-already-requested`.
  - A declined payment ends the order (section 4). There is no second attempt.
- **One transaction** records the request (`OrderPayments`: method, key, `payBy`) and moves the saga to `RequestingPayment`. The request is not a status change, but it increases the order's `Version`, which is the ETag. The step then runs inline, as checkout's first step does, and the answer is `202` with the order.
- **The customer never confirms an order.** No request names an amount, a status or a payment result.

### 3. The saga: three new states

| State | Action | Outcomes |
|---|---|---|
| `AwaitingPayment` | The deadline timer (unchanged), at `paymentDueAt` + `ExpiryGrace` | The customer's payment request moves the saga to `RequestingPayment`. |
| `RequestingPayment` | Create the payment at Payment with the **identical, persisted request**:<br>- key `order-{orderId}`<br>- the order's own total and currency<br>- the tenant, the number and the customer subject<br>- `payBy` and the method | `201`/`200`: the `paymentId` is recorded, and the saga moves to `AwaitingPaymentResult` (the deadline timer).<br>`409 payment-window-elapsed` or `409 order-closed`: the order becomes `Expired` (`PaymentWindowElapsed`), and the saga moves to `ReleasingReservation`.<br>Transient: retried with backoff until the deadline, then `Expired` (`PaymentWindowElapsed`) and `ReleasingReservation`.<br>A contract defect (`400`, `422 idempotency-key-reused`, `409 payment-exists`, an answer for another order): `Stuck`. |
| `AwaitingPaymentResult` | The deadline timer | The deadline: `Expired` (`PaymentWindowElapsed`), then `ReleasingReservation`.<br>The events of section 4. |
| `CommittingReservation` | Commit the reservation at Inventory | `200 Committed`: the order becomes **`Confirmed`**, `OrderConfirmed` is published, and the saga moves to `Completed`.<br>`409 reservation-expired`: the order becomes `Expired` (`ReservationExpired`), and the saga moves to `Completed`. The reservation has ended, and Payment refunds (section 6).<br>`409 reservation-released`: impossible, because only Order releases, so `Stuck`.<br>Transient: retried up to `MaxAttempts`, then `Stuck`. |

- **The deadline is unchanged:** `paymentDueAt` + `ExpiryGrace`. It applies in `AwaitingPayment`, `RequestingPayment` and `AwaitingPaymentResult`.
  - `CommittingReservation` has no deadline: Inventory answers the commit definitively, `Committed` or expired, so it ends by itself.
- **`ReservationExpired`** (ADR-033 section 6) in `RequestingPayment`, `AwaitingPaymentResult` or `CommittingReservation` makes the order `Expired` (`ReservationExpired`) and moves the saga to `Completed`, as in `AwaitingPayment`.
- **Every remote call stays idempotent:**
  - the payment create, by its key and the identical request
  - the commit, as a state transition (`200` unchanged when already committed)
  - the release

  A repeated step after a crash or a lost lease is safe. **A lost answer is never interpreted.**

### 4. Payment results: Order's inbox consumer `order.payments`

Order consumes `PaymentSucceeded` v1 and `PaymentFailed` v1 from `payment.events` (ADR-036). It validates each fact in the transaction of its processed-event record, then locks the order and its saga:

- **Matching:**
  - The order is found by the payload's `orderId` and the envelope's `tenantId`.
  - The fact's `paymentId` (`aggregateId`) must equal the recorded one. If the create answer was lost, Payment's one-payment-per-order rule makes it safe to record the ID now.
  - For a success, the amount and currency must equal the order's total.
  - **A mismatch never confirms anything.** It is a recorded no-op, logged at Warning and counted. The order then ends at its deadline, and Payment refunds.
- **The order is `AwaitingPayment` and the saga is `RequestingPayment` or `AwaitingPaymentResult`:**
  - `PaymentSucceeded`: the payment is recorded as succeeded, and the saga moves to `CommittingReservation`. **The order is not confirmed yet.**
  - `PaymentFailed` with reason `Declined`: the order becomes `CheckoutFailed` (`PaymentDeclined`, a new value of the open set). It gives its cart claim up, and the saga moves to `ReleasingReservation`.
  - `PaymentFailed` with another reason: the order becomes `Expired` (`PaymentWindowElapsed`), and the saga moves to `ReleasingReservation`.
- **Any other state, including every terminal order:** a recorded no-op. **A late success never reopens an order.** Payment learns the closure from `OrderCancelled` or `OrderExpired` and refunds (section 6).
- **A duplicate fact** is refused by the inbox's primary key. The idempotent transitions above make a redelivery under another event ID harmless as well.

### 5. Confirmation (ADR-013 rule 4)

**`Confirmed` requires all three of these, checked by `CustomerOrder.Confirm`:**

- the order is `AwaitingPayment`
- a matching `PaymentSucceeded` was accepted
- Inventory answered the commit with `Committed`

`OrderConfirmed` v1 is then written to the outbox in the same transaction. No other path leads to `Confirmed`. `Confirmed` has no transition in Phase 8: fulfilment and the cancellation of confirmed orders are separate workflows (ADR-013 rule 6).

### 6. Late success and compensation

| Situation | What happens |
|---|---|
| The charge succeeds in time | `PaymentSucceeded` leads to the commit, then `Confirmed`, `OrderConfirmed`. Payment records the confirmation (`OrderOutcome = Confirmed`). |
| The charge succeeds after the order expired or was cancelled | Order: a recorded no-op (the order is terminal). Payment: `OrderExpired` or `OrderCancelled` is recorded as a closure, so the success moves to `RefundPending`, whichever fact arrived first. |
| The charge succeeds, but the commit answers `409 reservation-expired` | Order: `Expired` (`ReservationExpired`), and `OrderExpired` is published. Payment refunds on that event. |
| Ambiguous until the deadline | Order expires the order at its deadline. Payment stops sending at `payBy`, keeps reconciling, and refunds if the charge turns out to have succeeded. |
| The refund fails | Payment retries with new refund attempts, up to its bound, then requires intervention (ADR-034 section 5). The charge is never marked refunded falsely. |

- **The order's status never depends on the refund.** It stays `Expired` or `Cancelled`, and the refund is Payment's own durable responsibility.
- **Every compensation is idempotent:**
  - The release is a state transition.
  - A refund attempt has a deterministic key.
  - The closure is recorded once per order, and its event is deduplicated by Payment's inbox.

### 7. Cancellation while a payment is in flight (amends ADR-031 section 8, owner decision)

- **A customer may cancel while the saga is in `AwaitingPayment`, `RequestingPayment` or `AwaitingPaymentResult`.** The order becomes `Cancelled` at once, `OrderCancelled` is published, and the saga releases the reservation.
- **Payment, on `OrderCancelled`:**
  - A payment that was never sent fails (`OrderClosed`).
  - One that is in flight is reconciled, and refunded if it succeeded.
  - A closure that arrives before the payment exists is recorded, and a later create answers `409 order-closed`.
- **Once a success has been accepted** (`CommittingReservation`), cancellation answers `409 order-not-cancellable`. The order is being confirmed, and cancelling a confirmed order is a separate workflow.

### 8. Authorization and configuration

- **The service client.** Order calls Payment with its service client `svc-order`, scope `svc.payment.payments` (audience `payment-api`). Payment's allow-list is empty by default, and deployment configuration adds `svc-order`.
- **New settings:**
  - `Order:Payment:BaseAddress`, with the Development default `https://localhost:7107/`. It must use HTTPS and is required outside Development, like the other dependencies.
  - `Order:Checkout:PaymentSubmissionMargin`, 2 minutes by default: 0 to 10 minutes, and less than the payment window.
- **Kafka dependency.** Kafka becomes a prerequisite of **confirmation**: payment results travel as events. It is still not a prerequisite of checkout, of reads, or of the deadline. Without Kafka, every awaiting order still ends at its deadline, and Payment refunds once the events flow again.

## Consequences

- **Positive:**
  - `Confirmed` is reachable only through a trusted success and a committed reservation, both verified in one transaction.
  - A late success never resurrects an order, and it is always refunded.
  - Every step and compensation is a durable row with a due time, so a restart loses nothing.
- **Positive:** orchestration stays in Order (ADR-013 rule 1). Payment owns only its financial facts, and Inventory's contract is unchanged.
- **Negative:**
  - A customer can be charged and then refunded: a late success, a cancellation during an in-flight charge, or a lost commit race.
  - A declined payment ends the order. The customer checks out again.
- **Negative:**
  - Confirmation needs Kafka, so a broker outage longer than the payment window expires paid orders, which are then refunded.
  - The 15-minute window, at most Inventory's `MaxLifetime`, stays a production gate (ADR-031 section 10).

## Alternatives considered

- **Commit first, then charge:** a decline would need a reversal of the commit, which Inventory does not offer. Rejected.
- **Holding the order open past the reservation's expiry for an unresolved payment:** the stock is gone at `expiresAt` whatever Order does, so the order could not be fulfilled. Rejected for the refund.
- **Payment consumes `OrderAwaitingPayment` and the customer pays at Payment:** the event carries no customer subject (ADR-033 section 1), so Payment could not authorize the payer without a new internal order read or a v2 with the subject. Coordination would also be split across two services. Rejected.
- **Order commands the refund over HTTP:** this needs a second compensation path in Order for terminal orders, whose sagas have completed. Payment learning closures from events that Order already publishes is simpler, and it covers every ordering. Rejected.
- **Allowing a new payment after a decline:** it is more forgiving for the customer, but it means several payments per order and attempt bookkeeping. It is deferred; the customer checks out again.
- **Refusing cancellation while a payment is in flight:** fewer refunds, but a customer could not back out of a hanging payment for up to 15 minutes. Rejected by the owner.

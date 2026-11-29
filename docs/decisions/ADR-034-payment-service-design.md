# ADR-034: Payment Service Design

- **Status:** Accepted (2026-11-29, by the project owner, with the Phase 8 plan)
- **Date:** 2026-11-29
- **Phase:** 8 (Payment)
- **Related:**
  - [ADR-002](ADR-002-clean-architecture-per-service.md), [ADR-003](ADR-003-database-per-service.md) and [ADR-011](ADR-011-per-service-data-store-assignment.md): four layers, and Payment's own SQL Server database
  - [ADR-009](ADR-009-selective-cqrs.md) and [ADR-010](ADR-010-no-mandatory-event-sourcing.md): selective CQRS, no event sourcing, no mediator
  - [ADR-013](ADR-013-saga-based-workflow-coordination.md) and [ADR-031](ADR-031-order-service-and-checkout-saga.md): checkout is orchestrated by Order, and Payment is a participant
  - [ADR-014](ADR-014-logical-tenant-isolation.md): a tenant ID is not proof
  - [ADR-017](ADR-017-token-session-and-protocol-strategy.md): storefront user tokens and `svc-` service clients, validated locally
  - [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md), [ADR-028](ADR-028-inventory-integration-events-and-shared-outbox-building-block.md) and [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md): the outbox and inbox building block
  - [ADR-035](ADR-035-checkout-payment-and-order-confirmation.md): the checkout flow that uses this service
  - [ADR-036](ADR-036-payment-events-and-multiple-inbox-consumers.md): Payment's events and its consumer
- **Resolves:** the SERVICE_CATALOG section 7 responsibilities for Phase 8 ("payment authorization (simulated)", "payment status and payment transaction records", "payment failure handling", "void and refund workflows"). It chooses **charge and refund** (section 3), by owner decision.
- **Design and evidence:** [PHASE_8_PAYMENT.md](../architecture/PHASE_8_PAYMENT.md). **Contract:** [PAYMENT_API_CONTRACT.md](../api/PAYMENT_API_CONTRACT.md). **Operations:** [PAYMENT_OPERATIONS.md](../operations/PAYMENT_OPERATIONS.md).

## Context

- **No order can be confirmed yet.** ADR-013 rule 4 requires stock reserved **and** payment succeeded before `OrderConfirmed`. Phase 7 stops at `AwaitingPayment` (ADR-031 section 10).
- **Payments are simulated** (CLAUDE.md, PROJECT_DECISIONS section 10). Raw card data is never collected, stored or processed. No real provider adapter exists, and none is chosen here.
- **Inventory's contract** (INVENTORY_API_CONTRACT.md section 7):
  - A reservation is active for at most its lifetime (15 minutes by default), then Inventory expires it itself. No extension exists.
  - Commit is idempotent. `409 reservation-expired` and `409 reservation-released` are definitive. **A committed reservation cannot be reversed.**
- **A real provider can answer ambiguously.** A timeout or a lost answer does not mean that the charge failed. A charge can also complete after the caller stopped waiting.
- **Money:** Order's amounts are exact `decimal(19,2)` values in `EUR`, `USD`, `GBP` or `TRY`, at most 1,000,000,000 × 99 × 50 (ADR-031 section 4).

## Decision

### 1. Service and data ownership

- **Structure.** `EnterpriseCommerce.Payment` uses the four-layer structure and its own SQL Server database `PaymentDatabase`. It reads no other service's database, and no other service's project is referenced.
- **Payment owns:**
  - payments and their provider operations (charges and refunds)
  - the append-only transition history
  - the idempotency of payment creation
  - order closures learned from Order's events
  - its outbox and processed-event records
- **Payment never owns:**
  - orders, order statuses, totals, stock or reservations
  - customers' identities or credentials
- **Payment stores references only.** It keeps the order ID and number, the merchant's tenant ID, the customer subject (for read authorization) and the amount Order stated.
- **No card data exists anywhere.** A payment method is a **synthetic token** (section 4), never a card number, CVV or cardholder credential.

### 2. Who may create a payment, and the trusted amount

- **Only Order creates payments,** through `POST /internal/v1/payments`, with:
  - its service client `svc-order` (`private_key_jwt`)
  - scope `svc.payment.payments`, audience `payment-api`
  - Payment's own allow-list `Payment:Payments:AllowedClientIds`, **empty by default**
- **Order states the amount, the currency and the deadline from its own order** (ADR-035). A customer never sends an amount, a status or a provider result to Payment.
- **The authorization rests on the authenticated service client,** never on a request value. Payment trusts the stated amount because the caller is the order's owner service.
- **A customer reads their own payments only.** `GET /api/v1/payments/{paymentId}` accepts storefront user tokens (`ec-storefront`, `ec_ptype=user`, not a `svc-` client). The owner is the subject Order stated at creation, and any other payment answers `404`. The customer never creates, cancels or refunds a payment directly.
- **No internal operation is routed by the Gateway.** Operator recovery is a runbook procedure (section 9).

### 3. Charge and refund (owner decision)

The simulated provider models **one charge and its refunds**. Authorization, capture and void are not modelled.

- **A successful charge is the "payment authorization (simulated)" of ADR-013 rule 4.** It is a successful authorization with immediate capture. ADR-035 records this reading.
- **Compensation is a refund.** A refund is needed when a charge succeeded for an order that can no longer be confirmed. That happens when the order closed (cancelled or expired) before it accepted the payment, or when its reservation could not be committed.
- **Why charge and refund:** two provider operations instead of three or four. It needs no capture step after confirmation, which could fail after the order is confirmed, and no void path. The late-success case needs compensation in every model, and a refund covers it.
- **The cost:** compensation moves money twice. The customer sees a charge and then a refund. A real provider adapter could add authorization and void later, behind the same port, without changing Order.
- **Customer-requested refunds** of a confirmed order remain post-MVP (PROJECT_DECISIONS section 11, ADR-013 rule 6). Phase 8 refunds only as checkout compensation.

### 4. The provider port and the simulated provider

**The port** (Application layer, no infrastructure types):

| Operation | Answers |
|---|---|
| `Charge(key, amount, method, reference)` | `Succeeded(providerReference)`, `Declined(code)`, `Pending(providerReference)`, `Unknown`, `Unavailable` |
| `GetCharge(key)` | the same, or `NotFound` |
| `Refund(key, chargeReference, amount)` | `Succeeded(providerReference)`, `Failed(code)`, `Pending(providerReference)`, `Unknown`, `Unavailable` |
| `GetRefund(key)` | the same, or `NotFound` |

- **The answers:**
  - `Unknown` is a timeout or a lost answer. **It never means failed.**
  - `Unavailable` means the provider refused to process the request now.
  - `NotFound` means the provider has no operation under that key.
- **Every operation has a stable idempotency key:**
  - `charge-{paymentId}` for the charge
  - `refund-{paymentId}-{n}` for refund attempt `n`

  A retry of the same logical operation always sends the same key and the identical request. A provider must never create a second operation for a known key.
- **The simulated provider** lives in `Payment.Infrastructure` (`Providers/Simulated`). It is the only provider, so it runs in Release builds too, unlike the Debug-only development adapters of ADR-018.
- **Its ledger is durable.** It keeps the books an external provider would keep in a `simulator` schema of the Payment database. It uses its **own connection** and is never enlisted in Payment's transactions. Its operations therefore survive a Payment restart, and a reconciliation after a restart finds them. This shared database is a simulation shortcut: a real provider is a remote system.
- **Its outcomes are deterministic.** They come from the synthetic method token, and no randomness exists:

  | Token | Charge | Refund |
  |---|---|---|
  | `sim-approve` | `Succeeded` | `Succeeded` |
  | `sim-decline` | `Declined` (`card-declined`) | n/a |
  | `sim-timeout-approve` | Records `Succeeded`, answers `Unknown` | `Succeeded` |
  | `sim-timeout-decline` | Records `Declined`, answers `Unknown` | n/a |
  | `sim-delayed-approve` | `Pending`; `Succeeded` once `DelayedResultAfter` has passed | `Succeeded` |
  | `sim-delayed-decline` | `Pending`; `Declined` once `DelayedResultAfter` has passed | n/a |
  | `sim-unavailable-then-approve` | `Unavailable` for the first 2 calls (nothing recorded), then `Succeeded` | `Succeeded` |
  | `sim-unavailable` | Always `Unavailable` | n/a |
  | `sim-refund-fail-once` | `Succeeded` | The first refund `Failed` (`refund-rejected`), the next `Succeeded` |
  | `sim-refund-fail` | `Succeeded` | Always `Failed` |
  | `sim-refund-timeout` | `Succeeded` | Records `Succeeded`, answers `Unknown` the first time |
  | any other token | `Declined` (`unknown-method`) | n/a |

- **Its idempotency:**
  - A repeated call with a known key returns the recorded operation, and its counter shows the repeat.
  - A refund for an unknown charge, or for another amount, answers `Failed` (`invalid-refund`).
- **Selection is explicit.**
  - `Payment:Provider:Kind` is required and has no default.
  - `Simulated` is the only kind. It is **refused when the host environment is `Production`**, so the service fails at startup. A real adapter is a production gate, and the simulator never silently becomes one.

### 5. The payment state machine

Each status has one meaning:

- **`Initiated`.** Recorded, and the charge has never been sent (no attempt recorded as sent).
- **`Processing`.** The provider accepted the charge, and its result is pending.
- **`Unresolved`.** A charge was sent, and its outcome is unknown: an `Unknown` or `Unavailable` answer, or a crash after sending. **Reconciliation** queries the provider by the same key.
- **`Succeeded`.** Charged. The order may confirm it.
- **`Failed`** (terminal). Not charged:
  - `Declined`, a definitive decline
  - `PaymentWindowElapsed`: never sent before `payBy`, or definitively not found after it
  - `OrderClosed`: the order closed before anything was sent
- **`RefundPending`.** A succeeded charge whose order closed. A refund is being sent or reconciled.
- **`Refunded`** (terminal). The charge is fully refunded.
- **`RequiresIntervention`.** Automatic work stopped, and an operator requeues the payment (section 9). It records `ResumeStatus` and an `InterventionReason`:
  - `ReconciliationTimedOut`: no definitive outcome within `ReconciliationTimeout`
  - `RefundFailed`: refund attempts exhausted
  - `ProviderContractViolation`: an answer that contradicts the recorded operation

**The legal transitions**, and nothing else (a table in `Payment.Domain`, tested exhaustively):

| From | To |
|---|---|
| `Initiated` | `Processing`, `Unresolved`, `Succeeded`, `Failed`, `RequiresIntervention` (a contradicting first answer; it resumes as `Unresolved`) |
| `Processing` | `Succeeded`, `Failed`, `Unresolved`, `RequiresIntervention` |
| `Unresolved` | `Processing`, `Succeeded`, `Failed`, `RequiresIntervention` |
| `Succeeded` | `RefundPending` |
| `RefundPending` | `Refunded`, `RequiresIntervention` |
| `RequiresIntervention` | its `ResumeStatus` only (`Processing`, `Unresolved` or `RefundPending`) |

**The rules:**

- **Terminal statuses** (`Failed`, `Refunded`) never reopen. A late or repeated provider answer leaves them unchanged.
- **A charge is never declared failed without a definitive answer.** That means a decline, or `NotFound` from `GetCharge` once both of these hold:
  - the time is past `payBy`
  - `SubmissionSettleTime` (1 minute by default) has passed since the last send

  `Unknown`, `Unavailable` and timeouts never fail a payment.
- **No charge is sent at or after `payBy`.** At `payBy`, a payment that was never sent becomes `Failed` (`PaymentWindowElapsed`). One that was sent is reconciled.
- **The order's outcome** is a separate column, `OrderOutcome`, learned from Order's events (ADR-036):
  - `Pending`, `Confirmed` or `Closed`
  - A `Succeeded` payment whose order is `Closed` moves to `RefundPending` at once, whichever fact arrives first.
  - A closed order's payment that was never sent becomes `Failed` (`OrderClosed`).
- **A refund attempt:**
  - Only one is open at a time.
  - A new attempt (`n + 1`) is created only after attempt `n` is definitively `Failed`, after the backoff. Up to `RefundMaxAttempts` (5) are made, then `RequiresIntervention` (`RefundFailed`) follows.
  - `Unknown` and `Unavailable` are reconciled with `GetRefund` under the same key. `NotFound` resends the same key: a refund has no deadline.
  - **A charge is never marked refunded without the provider's `Succeeded`.**
- **Reconciliation is bounded** by `ReconciliationTimeout` (24 hours by default) from entering `Processing`, `Unresolved` or `RefundPending`. Past it, the payment requires intervention.
- **Every transition:**
  - increments `Version`
  - appends a `PaymentTransitions` row (from, to, reason, correlation and causation IDs, database time)
  - commits in the same transaction as its operation change and its outbox rows

  An append-only trigger refuses updates and deletes of the history.

### 6. Idempotency and concurrency

- **Creation:**
  - **Scope:** the key is scoped per calling client. Order sends `order-{orderId}`.
  - **Fingerprint:** SHA-256 of the canonical request (`payment-create/v1`, the order ID, the tenant, the order number, the subject, the amount, the currency, `payBy` and the method).

  | Request | Answer |
  |---|---|
  | The same key and fingerprint | `200` with the payment in its current state (a replay) |
  | The same key, another fingerprint | `422 idempotency-key-reused`; nothing changes |
  | Another key for an order that has a payment | `409 payment-exists` |
  | An order whose closure Payment already recorded | `409 order-closed`; nothing is stored |
  | `payBy` already passed | `409 payment-window-elapsed`; nothing is stored |

  - **Unique indexes:** (`ClientId`, `IdempotencyKey`) and `OrderId`. Concurrent duplicates create one payment. The loser re-reads the winner and replays it.
  - **Retention:** a payment keeps its key for its lifetime. No deletion exists in Phase 8, and the volume is one row per order.
- **The create–closure race:**
  - The create path locks the key range of `Payments` and `OrderClosures` for the order (`UPDLOCK, HOLDLOCK`) before it inserts.
  - The closure path locks the same range of `Payments` before it records anything.
  - A create and a closure for one order are therefore serialized, and neither can miss the other.
- **Provider operations:**
  - **Persisted first.** Every operation (`ProviderOperations`) exists with its unique key and amount before its first call.
  - **Marked before every send.** A short transaction marks the operation sent (attempt count, time) before each call. A crash after the call is therefore never mistaken for "never sent".
  - **Applied under the lease.** The answer is applied in a second short transaction, under the payment's lease.
- **Locks:**
  - Every state change locks the payment row (`UPDLOCK, ROWLOCK`), re-reads it and decides.
  - `Version` is a concurrency token, and `rowversion` is a backstop.
  - **No in-memory lock, and no Redis lock,** is used for financial correctness.

### 7. Workers, leases and recovery

- **The worker.** One background worker per instance, with no leader, claims due payments: `UPDATE TOP (20) ... WITH (UPDLOCK, READPAST, ROWLOCK)`, under a 60-second lease on SQL Server's clock. This is the technique of Order's saga worker and Inventory's expiry worker.
  - Up to 4 payments are processed in parallel.
  - A result is written only while the lease is still the writer's. A lost lease discards the result, and the next holder repeats the idempotent call.
- **Due work by status:**
  - **`Initiated`:** send the charge (before `payBy`).
  - **`Processing` and `Unresolved`:** query the charge.
  - **`RefundPending`:** send or query the open refund.
  - **Everything else** has no due time.
- **Retries:**
  - Backoff is exponential from 1 second, doubling up to a 5-minute cap, with ±20 % jitter.
  - Retries in `Initiated` are bounded by `payBy`, and in the reconciling statuses by `ReconciliationTimeout`.
- **The first charge attempt runs inline** in the create request, leased to the request, within the caller's timeout. The worker continues otherwise.
- **Shutdown:** no new batch is claimed, and the steps in flight finish. A step that was cut off is repeated after its lease expires.
- **A restart loses nothing.** Every payment, operation and pending decision is a row with a due time. Nothing lives only in memory.

### 8. Persistence

`PaymentDatabase` holds these tables (EF Core migrations, `decimal(19,2)`, UTC `datetimeoffset`, database time for every decision):

| Table | Holds |
|---|---|
| `Payments` | The aggregate:<br>- status, reasons, `ResumeStatus`, `OrderOutcome`<br>- `PayBy` and the amount<br>- the idempotency columns<br>- the due time and attempts, and the lease<br>- `Version` and `rowversion`<br><br>Unique indexes on `OrderId` and (`ClientId`, `IdempotencyKey`). |
| `ProviderOperations` | Each charge and refund attempt: kind, sequence, unique `IdempotencyKey`, amount, status, provider reference, send and query counts and times. It has a foreign key to its payment. |
| `PaymentTransitions` | The append-only history, with primary key (`PaymentId`, `Version`) |
| `OrderClosures` | An order closure that arrived before any payment, with primary key `OrderId` |
| `OutboxMessages`, `ProcessedEvents` | The building block's tables |
| `simulator.Operations` | The simulated provider's ledger (section 4) |

- **Check constraints back the domain rules:** the allowed statuses and reasons, positive amounts with at most the order maximum, and the supported currencies.
- **No foreign key or reference to another service's database exists.**

### 9. Operations and observability

- **Operator recovery** is a runbook SQL procedure, consistent with Order's requeue (ORDER_OPERATIONS.md section 5). In one transaction, it:
  - moves a `RequiresIntervention` payment back to its `ResumeStatus`
  - resets the attempts and the reconciliation start
  - appends a `PaymentTransitions` row with the reason `OperatorRequeue` and the operator's name

  It is idempotent: it applies only `WHERE Status = 'RequiresIntervention'`.
- **Health:**
  - `/health/live`, and `/health/ready` (the database is reachable and every migration is applied)
  - `/health/outbox` and `/health/consumer`
  - `/health/payments`. It reports `Degraded` when a payment requires intervention, when a payment has been unresolved longer than `StaleAfter`, when a succeeded payment has had no order outcome for longer than `StaleAfter`, or when the worker is failing. Only readiness takes the service out of rotation.
- **Meter `EnterpriseCommerce.Payment`,** with bounded tags only (operation, outcome, status, reason, never an ID):
  - creations
  - provider calls and their durations
  - transitions
  - refunds
  - closures applied
  - the gauges of unresolved, refund-pending, intervention and awaiting-order-outcome payments, and the oldest unresolved age
- **Logs:**
  - `LoggerMessage` events in the 6000–6199 range, which no service uses
  - never a method token, a provider reference with a customer, a token, a key or a request body

## Consequences

- **Positive:**
  - Every financial operation has one stable key, persisted before its first call, so no retry, restart or concurrent worker creates a second charge or refund.
  - Ambiguity is explicit (`Unresolved`) and reconciled by query, never guessed.
- **Positive:**
  - The simulator is deterministic and durable. Every failure mode the workflow must survive is reproducible in automated tests, including restarts.
  - The provider is a port, so a real adapter replaces the simulator without changing the domain, the application layer or Order.
- **Positive:** no new technology, framework or lock service. The worker reuses the lease technique already accepted twice.
- **Negative:**
  - A compensation refunds a real charge: the customer sees both. Authorization and void would avoid that, at the cost of a capture step after confirmation.
  - Reconciliation by query depends on the provider keeping operations by key. A real adapter must verify that `NotFound` is definitive after its own settle time.
- **Negative:**
  - The simulator's ledger shares the Payment database, a shortcut that a real deployment does not have.
  - Production startup is refused until a real adapter exists.

## Alternatives considered

- **Authorize, capture and void** (rejected by the owner for Phase 8): it needs no refund for late authorizations, but it adds a capture step after confirmation that can fail on a confirmed order, plus void and capture failure paths.
- **The customer calls Payment directly, and Payment reads the order from Order:** this needs a new internal order read, and it splits the coordination between two services. Rejected for Order-initiated payments (ADR-035), which keeps orchestration in Order (ADR-013 rule 1).
- **Treating a timeout as a decline:** a charge that later succeeds would be collected with no order and never refunded. Rejected.
- **An in-memory simulator:** a restart would forget charges, so reconciliation after a restart could not be tested honestly. Rejected for the durable ledger.
- **Provider callbacks (webhooks):** an unauthenticated public endpoint for a simulated provider. Polling by key gives the same guarantees here. Rejected for Phase 8; a real adapter may add verified callbacks that feed the same transitions.
- **A Redis lock or a leader per payment:** Redis is never the system of record for payments (ADR-006), and SQL Server leases already serialize the work. Rejected.

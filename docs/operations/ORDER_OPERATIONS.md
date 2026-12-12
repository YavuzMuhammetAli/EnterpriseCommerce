# Order Operations

How to run, configure, observe and recover the Order service.

- **Decisions:** [ADR-031](../decisions/ADR-031-order-service-and-checkout-saga.md), [ADR-032](../decisions/ADR-032-cart-checkout-hand-off-to-order.md) and [ADR-033](../decisions/ADR-033-order-integration-events-and-the-inbox-consumer.md); since Phase 8, [ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md) and [ADR-036](../decisions/ADR-036-payment-events-and-multiple-inbox-consumers.md).
- **Contracts:** [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md) and [ORDER_EVENTS.md](../events/ORDER_EVENTS.md).
- **Design, evidence and production gates:** [PHASE_7_ORDER.md](../architecture/PHASE_7_ORDER.md) and [PHASE_8_PAYMENT.md](../architecture/PHASE_8_PAYMENT.md).

## 1. Local start

Order runs on `https://localhost:7106` (HTTP `5106`). A checkout needs Identity, Cart, Catalog and Inventory, and Order calls each of them by its own address. A payment request also needs Payment (7107, [PAYMENT_OPERATIONS.md](PAYMENT_OPERATIONS.md)), and its result arrives through Kafka. Reads and cancellations need only SQL Server.

1. Generate the development clients once: `dotnet run deploy/dev/bff-dev-keys.cs`. The keys are written outside the repository, to `~/.enterprisecommerce/bff-dev`, and the command is safe to repeat.
2. Start the infrastructure: `docker compose --profile sqlserver up -d --wait` (add `--profile kafka` for events), or use LocalDB.
3. Load the generated settings into each service's shell, then start it with `dotnet run --launch-profile https`:

   | Service | Generated script | What it adds for Order |
   |---|---|---|
   | Identity (7101) | `identity-clients.ps1` / `.sh` | the `svc-order` client with `svc.inventory.reservations` (`inventory-api`), `svc.cart.checkout` (`cart-api`) and `svc.payment.payments` (`payment-api`) |
   | Payment (7107) | `payment-services.ps1` / `.sh` | `Payment__Payments__AllowedClientIds__0=svc-order` |
   | Cart (7105) | `cart-checkout.ps1` / `.sh` | `Cart__Checkout__AllowedClientIds__0=svc-order` |
   | Inventory (7104) | `inventory-services.ps1` / `.sh` | `Inventory__Reservations__AllowedClientIds__0=svc-order` |
   | Fulfillment (7108), a caller of Order | `fulfillment-services.ps1` / `.sh` | `Order__FulfillmentSnapshots__AllowedClientIds__0=svc-fulfillment` (Phase 9). Until the Fulfillment development wiring generates it, set it by hand in Development. |
   | Notification (7109), a caller of Order | the Phase 10 development wiring of `deploy/dev/bff-dev-keys.cs` (ADR-043 section 6) | `Order__NotificationContexts__AllowedClientIds__0=svc-notification`. Until the wiring generates it, set it by hand in Development. |
   | Catalog (7103) | `catalog-tenant-merchant.ps1` / `.sh` | nothing: Order reads Catalog's public product endpoint anonymously |
   | Order (7106) | `order-services.ps1` / `.sh` | `Order__ServiceClient__TokenEndpoint`, `PrivateKeyPath` and `KeyId` |

4. For Order itself, also set (environment or user secrets, never committed):

   ```bash
   export ConnectionStrings__OrderDatabase='Server=(localdb)\MSSQLLocalDB;Database=EnterpriseCommerce_Order;Integrated Security=true;TrustServerCertificate=true'
   export Order__Database__ApplyMigrationsAtStartup=true          # Development only
   export Order__Kafka__BootstrapServers=127.0.0.1:9094           # optional: relay and consumer
   dotnet run --project src/Services/Order/EnterpriseCommerce.Order.Api --launch-profile https
   ```

   Without `Order__Kafka__BootstrapServers` in Development, the relay and the consumer are disabled with a warning. Order events stay pending in `OutboxMessages`, and the saga's own deadline still ends expired reservations.
5. Through the Gateway, the customer API is `http://localhost:7000/api/v1/orders` (route `order-api`). The storefront BFF forwards the customer's `ec-storefront` token.

On a broker created before Phase 7 or 8, create the new topics once: `docker compose --profile kafka run --rm kafka-init` (`order.events`, `order.inventory-reservations.dlt`, `payment.events` and `order.payments.dlt`).

## 2. Configuration

Every section is validated at startup. Outside Development the service refuses to start without its service client, the HTTPS base addresses and a mutual-TLS broker.

| Setting | Default | Notes |
|---|---|---|
| `ConnectionStrings:OrderDatabase` | none (required) | SQL Server. Never committed. |
| `Order:Database:ApplyMigrationsAtStartup` | `false` | Honoured in Development only. Elsewhere, migrations are applied as a deployment step. |
| `Order:Authentication:Issuer` | Development: `https://localhost:7101/` | Identity's issuer. `MetadataAddress` is optional. |
| `Order:Authentication:UserAudiences` | `ec-storefront` | The accepted customer audiences. A service token on a customer endpoint answers `403`. |
| `Order:Authentication:ServiceAudience` | `order-api` | The audience of service tokens issued for Order: only the two internal endpoints (the fulfillment snapshot and the notification context) accept it. |
| `Order:FulfillmentSnapshots:AllowedClientIds` | empty (denies everyone) | The `svc-` clients allowed to read `GET /internal/v1/orders/{orderId}/fulfillment-snapshot` (scope `svc.order.fulfillment-snapshots`): a deployment lists `svc-fulfillment`, and only it. A non-`svc-` entry refuses the startup. Never commit a client to it. |
| `Order:NotificationContexts:AllowedClientIds` | empty (denies everyone) | The `svc-` clients allowed to read `GET /internal/v1/orders/{orderId}/notification-context` (scope `svc.order.notification-context`, [ADR-043](../decisions/ADR-043-notification-recipient-resolution.md)): a deployment lists `svc-notification`, and only it. A non-`svc-` entry refuses the startup. Never commit a client to it. |
| `Order:ServiceClient:TokenEndpoint`, `Issuer`, `ClientId`, `PrivateKeyPath`, `KeyId`, `Timeout` | `ClientId` `svc-order`, `Timeout` 5 s | The `private_key_jwt` client. It obtains one token per scope and renews it once after a `401`. |
| `Order:Cart:BaseAddress`, `Timeout` | Development: `https://localhost:7105/`, 5 s | Cart's internal hand-off (scope `svc.cart.checkout`). |
| `Order:Catalog:BaseAddress`, `Timeout`, `MaxResponseBytes` | Development: `https://localhost:7103/`, 3 s, 1 MiB | The anonymous public product read. |
| `Order:Inventory:BaseAddress`, `Timeout` | Development: `https://localhost:7104/`, 5 s | Inventory's reservations (scope `svc.inventory.reservations`), including the commit after a payment success. |
| `Order:Payment:BaseAddress`, `Timeout` | Development: `https://localhost:7107/`, 5 s | Payment's internal payment creation (scope `svc.payment.payments`). Required, with HTTPS, outside Development. |
| `Order:Checkout:PaymentSubmissionMargin` | 2 min | `payBy` = `paymentDueAt` minus this margin: no charge starts later. 0 to 10 minutes, and shorter than the payment window. |
| `Order:Checkout:PaymentWindow` | 15 min | Whole seconds, 1 minute to 1 hour (at most Inventory's `MaxLifetime`). It is sent as the reservation's `expiresInSeconds`. |
| `Order:Checkout:ReservationTimeout` | 2 min | How long `ReservingStock` retries before the checkout fails as `InventoryUnavailable`. |
| `Order:Checkout:ExpiryGrace` | 30 s | Added to the reservation's `expiresAt` before the saga closes the payment window itself. |
| `Order:Checkout:CatalogParallelism` | 4 | 1 to 8 concurrent product reads per checkout. |
| `Order:Checkout:InitialBackoff`, `MaxBackoff`, `MaxAttempts` | 1 s, 5 min, 50 | The step retry policy, with ±20 % jitter. Reaching `MaxAttempts` makes the saga `Stuck`. |
| `Order:Checkout:CartCompletionMaxAttempts` | 5 | Attempts to clear the cart, after which the completion is `Abandoned`. The order is never affected. |
| `Order:Saga:Enabled` | `true` | The worker on every instance. When it is off, due sagas wait (Warning 5150). |
| `Order:Saga:PollInterval`, `BatchSize`, `LeaseDuration`, `MaxParallelism` | 1 s, 20, 60 s, 4 | The claim loop, using SQL Server's clock. |
| `Order:Saga:StaleAfter`, `BacklogInterval` | 15 min, 15 s | The health check and the backlog gauges. |
| `Order:Kafka:*` | no broker | `BootstrapServers`, the mutual-TLS settings and `MessageTimeout` (30 s), shared by the relay and the consumer (ADR-023 section 6). |
| `Order:Outbox:*` | topic `order.events` | The shared relay: `Topic`, `PollInterval`, backoff, halt threshold and retention (ADR-023 section 6). |
| `Order:Consumer:Topic`, `GroupId`, `DeadLetterTopic` | `inventory.events`, `order.inventory-reservations`, `<group>.dlt` | The inbox consumer (ADR-033 section 4). |
| `Order:Consumer:MaxProcessingAttempts` | 5 | Deterministic failures are dead-lettered after this many attempts. Transient failures are never dead-lettered. |
| `Order:Consumer:RetryInitialBackoff`, `RetryMaxBackoff` | 1 s, 60 s | 10 ms to 1 minute, and at most 2 minutes. |
| `Order:Consumer:ProcessedEventRetention`, `CleanupInterval`, `CleanupBatchSize` | 30 days, 1 h, 1000 | The retention is never below 8 days (the topic's 7 days plus a replay day). |
| `Order:Consumer:StaleAfter` | 2 min | `/health/consumer` reports Degraded without a recent poll. |
| `Order:Consumer:Events:ReservationExpired:SupportedVersions`, `PreferredVersion` | `[1]`, `1` | The version declaration (ADR-023 section 7). Every supported version must be implemented. |
| `Order:Consumer:Enabled` | `true` | Turns off the consumer only. |
| `Order:PaymentConsumer:*` | topic `payment.events`, group `order.payments`, dead letters `order.payments.dlt` | The second consumer (ADR-036 section 5): `PaymentSucceeded` and `PaymentFailed` v1. The same keys as `Order:Consumer`; `Enabled` turns it off alone. Without it, no order is ever confirmed: paid orders expire at their deadline and Payment refunds them. |

**Allow-lists at the other services.** Cart's `Cart:Checkout:AllowedClientIds`, Inventory's `Inventory:Reservations:AllowedClientIds` and Payment's `Payment:Payments:AllowedClientIds` are empty by default. A deployment lists `svc-order` there, and only `svc-order`. Never commit a test client to either.

## 3. Health

| Endpoint | Checks | Readiness |
|---|---|---|
| `/health`, `/health/live` | Nothing: the process answers | |
| `/health/ready` | SQL Server, and no pending migrations | yes |
| `/health/outbox` | The outbox relay (ADR-023 section 6) | never |
| `/health/consumer` | The `order.inventory-reservations` and `order.payments` consumers (one check each). Degraded when one stopped, has not polled within `StaleAfter`, or is retrying a message. Healthy when it is disabled by configuration. | never |
| `/health/checkout` | The saga backlog and the worker. Degraded with any stuck saga, with a remote step in progress longer than `Order:Saga:StaleAfter`, or when the worker is failing or not running. | never |

Kafka, Cart, Catalog and Inventory are never part of readiness. An outage of any of them degrades checkout, but never reads or cancellation.

## 4. Metrics and logs

**Meter `EnterpriseCommerce.Order`.** No label carries a customer, order, reservation or tenant.

| Instrument | Kind | Labels |
|---|---|---|
| `order.checkouts` | counter | `outcome` |
| `order.saga.steps` | counter | `step`, `result` |
| `order.compensations` | counter | `outcome` |
| `order.cancellations` | counter | `outcome` |
| `order.reservation_expired_events` | counter | `effect`: `applied`, `no_op`, `foreign`, `unknown_order`, `other_tenant`, `unknown_status` |
| `order.payment_requests` | counter | `outcome`: `requested`, `invalid`, `notfound`, `notpayable`, `differentmethod`, `windowelapsed` |
| `order.payment_results` | counter | `fact`, `effect`: `commit_started`, `checkout_failed`, `expired`, `mismatch`, `no_op`, `unknown_order`, `other_tenant` |
| `order.dependency.duration` | histogram, ms | `dependency` (`cart`, `catalog`, `inventory`, `payment`), `operation`, `outcome` |
| `order.saga.active`, `order.saga.stuck`, `order.saga.oldest_active_age_seconds` | gauges | |

**Meter `EnterpriseCommerce.Order.Outbox`** carries the shared relay's `outbox.*` instruments (ADR-023 section 6).

**Meters `EnterpriseCommerce.Order.Consumer` and `EnterpriseCommerce.Order.PaymentConsumer`** (one per consumer):

| Instrument | Labels |
|---|---|
| `consumer.messages` | `outcome` (`applied`, `duplicate`, `not_selected`, `unsupported_version`, `unsupported_type`, `dead_lettered`), `event_type` |
| `consumer.dead_lettered` | `reason` (the reason's kind, for example `payload-invalid`) |
| `consumer.retries` | `kind` (`transient`, `processing`, `dead_letter`) |
| `consumer.lag`, `consumer.running` | gauges |

**Log event IDs.** Logs are structured (Serilog). They never contain a token, a key or a customer subject beyond what the request log needs.

| ID | Level | Meaning |
|---|---|---|
| 5000 | Error | An unhandled exception: the request answered `500` without details |
| 5100 | Information | An order was placed as pending |
| 5105 | Information | A payment was requested |
| 5125 | Warning | Payment gave no definitive answer to the create; the saga decides |
| 5110 | Warning | No usable answer from Cart |
| 5120 | Warning | Inventory gave no definitive answer; the saga decides |
| 5140 | Warning | A saga step failed; the worker resumes it after the lease |
| 5141 | Error | **A saga is stuck**: see section 5 |
| 5150 | Warning | The saga worker is disabled |
| 5151 | Warning | A worker cycle failed on the database |
| 5160, 5161 | Warning | `ReservationExpired` with an unknown status, or naming another tenant's order |
| 5165, 5166 | Warning | A payment result that changed nothing (another tenant, a mismatching payment or amount); a `PaymentFailed` with an unknown reason |
| 3300 to 3349 | | The shared outbox relay |
| 3350 to 3365 | | The inbox consumer: disabled (3350), started, assigned, unsupported type (3356) and version (3357), not selected (3358), applied or duplicate (3359), transient retry (3360), processing failure (3361), dead-lettered (3362), dead-letter write failed (3363), cleanup |

## 5. Stuck sagas

A saga becomes `Stuck` after `Order:Checkout:MaxAttempts` failed attempts, or at once on a defect, such as a `400` or `422 idempotency-key-reused` from Inventory or Payment, a reservation answer that does not match the request, `409 payment-exists`, or a commit answered `409 reservation-released`. Automatic work stops. Error 5141 names the order and the step, `order.saga.stuck` counts it, and `/health/checkout` reports Degraded.

**What a stuck saga means for stock.** A reservation that Order did not release still ends through Inventory's own expiry, at the latest when the payment window ends. A stuck saga never holds stock indefinitely. The order, however, stays in its last state until an operator acts.

**Diagnose:**

```sql
SELECT s.OrderId, s.State, s.StuckInState, s.Attempts, s.LastFailureCategory, s.LastAttemptAt, o.Status, r.ReservationId, r.Status AS ReservationStatus
FROM CheckoutSagas s JOIN Orders o ON o.Id = s.OrderId LEFT JOIN OrderReservations r ON r.OrderId = s.OrderId
WHERE s.State = 'Stuck';

SELECT TOP (20) Step, Result, FailureCategory, At FROM CheckoutSagaAttempts WHERE OrderId = @orderId ORDER BY At DESC;
```

**Requeue, after the cause is fixed** (for example, the allow-list entry restored). It resumes the step the saga was stuck in, with a fresh attempt budget:

```sql
UPDATE CheckoutSagas
SET State = StuckInState, StuckInState = NULL, Attempts = 0,
    StepStartedAt = SYSUTCDATETIME(), NextAttemptAt = SYSUTCDATETIME(), DueAt = SYSUTCDATETIME()
WHERE OrderId = @orderId AND State = 'Stuck';
```

The next worker cycle claims it. Every remote call is idempotent: the reservation create and the payment create repeat the identical request under the key `order-{orderId}`, a commit of a committed reservation answers `200`, and a release of an ended reservation answers `200` with its terminal status. A requeue therefore never reserves, charges or commits twice. A requeued `ReservingStock` restarts its `ReservationTimeout` from now.

**Payment states (Phase 8).** A saga stuck in `RequestingPayment` still has its payment deadline: after a requeue past the deadline the order expires at once, and Payment never charges after `payBy`. A saga stuck in `CommittingReservation` holds an order whose payment succeeded: requeue it promptly after the cause is fixed. If its reservation has expired meanwhile, the order expires and Payment refunds the charge.

## 6. The consumer: dead letters and replays

- **Dead letters** (`order.inventory-reservations.dlt`) keep the original key, bytes and headers, plus `dlt-reason`, `dlt-consumer`, `dlt-source-topic`, `dlt-source-partition` and `dlt-source-offset`. A malformed message (envelope, payload or header/body mismatch, or an `eventVersion` missing from `publishedVersions`) is a producer defect: report it to the producer, never edit the message. A `processing-failed` letter is an Order defect: fix it, then republish the letter's bytes and headers to `inventory.events`. The inbox deduplicates it if it was in fact applied.
- **A transient failure** (SQL Server unavailable, a timeout, a deadlock) blocks the partition and retries with capped backoff. It is never dead-lettered. `/health/consumer` reports Degraded while it retries.
- **A replay** after an upgrade or a preference change (ADR-023 section 7): stop every instance, reset the group's offsets with `kafka-consumer-groups.sh --reset-offsets --group order.inventory-reservations --topic inventory.events --to-datetime <before the change> --execute`, then start. Facts with a record are skipped. A **preference change needs this gap replay** from before the switch point: without it, a dual-published fact whose first version was skipped before the change and whose second version arrives after it is applied from neither version (acceptance test C5c).
- **Order's second consumer** (`order.payments`, dead letters `order.payments.dlt`) follows the same rules. A `processing-failed` letter is republished to `payment.events`, and a replay resets `--group order.payments --topic payment.events`. Payment results are idempotent per order, so a replay never confirms or fails an order twice.
- **Records past retention** (30 days) are deleted. A replay from before the oldest record would apply those facts again, so replays never reach further back than the retention.

## 7. Migrations and rollback

| Migration | Adds | Rollback (`Down`) |
|---|---|---|
| `InitialOrderSchema` | Orders, lines, status history, reservations, sagas and attempts, the order number sequence, the outbox | Refused (error 50200) while any order exists |
| `InboxProcessedEvents` | `ProcessedEvents` | Refused (error 50203) while any processed-event record exists: dropping them would let a replay apply facts again |

Apply migrations as a deployment step, with the bundle or `dotnet ef database update`. In Development only, `Order:Database:ApplyMigrationsAtStartup` applies them. Rolling back a database that holds orders is destructive and is refused by design: restore from a backup instead. The order lines and the status history are append-only, enforced by triggers (errors 50201 and 50202).

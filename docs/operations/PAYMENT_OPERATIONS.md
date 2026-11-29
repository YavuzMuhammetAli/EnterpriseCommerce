# Payment Operations

How to run, configure, observe and recover the Payment service.

- **Decisions:** [ADR-034](../decisions/ADR-034-payment-service-design.md), [ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md) and [ADR-036](../decisions/ADR-036-payment-events-and-multiple-inbox-consumers.md).
- **Contracts:** [PAYMENT_API_CONTRACT.md](../api/PAYMENT_API_CONTRACT.md) and [PAYMENT_EVENTS.md](../events/PAYMENT_EVENTS.md).
- **Design, evidence and production gates:** [PHASE_8_PAYMENT.md](../architecture/PHASE_8_PAYMENT.md).

**Payments are simulated.** The only provider is the simulator (ADR-034 section 4). It never collects money, and the service refuses to start in the `Production` environment. No card data exists anywhere: a payment method is a synthetic token such as `sim-approve`.

## 1. Local start

Payment runs on `https://localhost:7107` (HTTP `5107`). It calls no other service. Order calls it, and it reads Order's events from Kafka.

1. Generate the development clients once: `dotnet run deploy/dev/bff-dev-keys.cs`. It registers `svc-order` at Identity with the scope `svc.payment.payments` (audience `payment-api`), and it writes `payment-services.ps1` / `.sh` with Payment's allow-list.
2. Start the infrastructure: `docker compose --profile sqlserver --profile kafka up -d --wait`. On a broker created before Phase 8, create the new topics once with `docker compose --profile kafka run --rm kafka-init` (`payment.events`, `order.payments.dlt` and `payment.orders.dlt`).
3. Load `payment-services.ps1` / `.sh` into Payment's shell, then set (environment or user secrets, never committed):

   ```bash
   export ConnectionStrings__PaymentDatabase='Server=(localdb)\MSSQLLocalDB;Database=EnterpriseCommerce_Payment;Integrated Security=true;TrustServerCertificate=true'
   export Payment__Database__ApplyMigrationsAtStartup=true        # Development only
   export Payment__Kafka__BootstrapServers=127.0.0.1:9094         # relay and consumer
   dotnet run --project src/Services/Payment/EnterpriseCommerce.Payment.Api --launch-profile https
   ```

   `appsettings.Development.json` selects `Payment:Provider:Kind=Simulated`. Without `Payment__Kafka__BootstrapServers` in Development, the relay and the consumer are disabled with a warning. Payments still settle, and nothing is charged after `payBy`, but Order learns no result: its orders expire at their deadline.
4. Restart Identity with the regenerated `identity-clients` script, and Order with `Order__Kafka__BootstrapServers` set. Order's Development default for `Order:Payment:BaseAddress` is `https://localhost:7107/`.
5. Through the Gateway, the customer read is `http://localhost:7000/api/v1/payments/{id}` (route `payment-api`). `/internal/**` is never routed.

## 2. Configuration

Every section is validated at startup.

| Setting | Default | Notes |
|---|---|---|
| `ConnectionStrings:PaymentDatabase` | none (required) | SQL Server. Never committed. The simulator's ledger (`simulator.Operations`) is in the same database. |
| `Payment:Database:ApplyMigrationsAtStartup` | `false` | Honoured in Development only. |
| `Payment:Authentication:Issuer`, `MetadataAddress` | Development: `https://localhost:7101/` | Identity's issuer. |
| `Payment:Authentication:ServiceAudience` | `payment-api` | The audience of service tokens. |
| `Payment:Authentication:UserAudiences` | `ec-storefront` | The customer audiences. |
| `Payment:Payments:AllowedClientIds` | empty | The service clients allowed to create payments (scope `svc.payment.payments`). **Empty in committed configuration**: deployment adds `svc-order`. |
| `Payment:Provider:Kind` | none (required) | `Simulated` is the only kind, and it is refused in `Production` (startup fails). Development sets it in `appsettings.Development.json`. |
| `Payment:Provider:Simulated:DelayedResultAfter` | 5 s | When a `sim-delayed-*` result becomes visible. 0 to 10 minutes. |
| `Payment:Provider:Simulated:Latency` | 0 | A fixed latency per call, for measurements. 0 to 10 seconds. |
| `Payment:Provider:Simulated:UnavailableCalls` | 2 | How many first calls of `sim-unavailable-then-approve` answer unavailable. 1 to 10. |
| `Payment:Processing:InitialBackoff`, `MaxBackoff` | 1 s, 5 min | The retry and polling backoff, exponential with ±20 % jitter. |
| `Payment:Processing:ReconciliationTimeout` | 24 h | How long a payment may stay without a definitive outcome (processing, unresolved, refund pending) before it requires intervention. 1 minute to 30 days. |
| `Payment:Processing:SubmissionSettleTime` | 1 min | How long after its last send a charge must stay not found, past `payBy`, before it is final. 0 to 1 hour. |
| `Payment:Processing:RefundMaxAttempts` | 5 | Refund attempts per round, before the payment requires intervention. A requeue starts a new round. |
| `Payment:Processing:MaxPaymentWindow` | 1 h | The latest `payBy` accepted from now. |
| `Payment:Worker:Enabled` | `true` | The worker on every instance. When it is off, due payments wait (Warning 6040). |
| `Payment:Worker:PollInterval`, `BatchSize`, `LeaseDuration`, `MaxParallelism` | 1 s, 20, 60 s, 4 | The claim loop, using SQL Server's clock. |
| `Payment:Worker:StaleAfter`, `OutcomeStaleAfter`, `BacklogInterval` | 30 min, 1 h, 15 s | Thresholds of `/health/payments`, and how often the backlog is counted. |
| `Payment:Kafka:*` | | The broker connection, shared by the relay and the consumer. Outside Development only mutual TLS is accepted, as for every service. |
| `Payment:Outbox:*` | topic `payment.events` | The relay (shared block, ADR-023). |
| `Payment:Consumer:*` | topic `order.events`, group `payment.orders`, dead letters `payment.orders.dlt` | The consumer (shared block, ADR-033 section 4). |

## 3. Health

Responses carry the status word only. `Degraded` answers `200`.

| Endpoint | Meaning |
|---|---|
| `/health`, `/health/live` | The process is alive. No dependency outage fails them. |
| `/health/ready` | The database is reachable and every migration is applied. Neither Kafka nor the provider is part of it. |
| `/health/outbox` | The event relay. It is never part of readiness. |
| `/health/consumer` | The `payment.orders` consumer. It is never part of readiness. |
| `/health/payments` | `Degraded` when a payment requires intervention, when a payment has had no definitive outcome for longer than `StaleAfter`, when a succeeded payment has had no order outcome for longer than `OutcomeStaleAfter` (Order may be stuck or Kafka down), or when the worker is failing or silent. It is never part of readiness. |

## 4. Metrics and logs

**Meter `EnterpriseCommerce.Payment`.** Tags are bounded: never a payment, order, customer, tenant or client.

| Instrument | Tags | Meaning |
|---|---|---|
| `payment.creations` | `outcome` | Create requests: `created`, `replayed`, `invalid`, `idempotency_key_reused`, `payment_exists`, `order_closed`, `payment_window_elapsed` |
| `payment.transitions` | `status`, `reason` | Every status change |
| `payment.steps` | `action`, `result` | Worker and inline steps: `advanced`, `waiting`, `intervention`, `skipped`, `lease_lost` |
| `payment.provider.duration` | `provider`, `operation`, `answer` | Provider calls (ms): `charge`, `get_charge`, `refund`, `get_refund` |
| `payment.order_facts` | `fact`, `effect` | Order's closures and confirmations applied |
| `payment.unresolved`, `payment.refund_pending`, `payment.requires_intervention`, `payment.awaiting_order_outcome` | | Gauges of the backlog |
| `payment.oldest_unresolved_age_seconds` | | The age of the oldest payment without a definitive outcome |

The relay and the consumer have their own meters, `EnterpriseCommerce.Payment.Outbox` and `EnterpriseCommerce.Payment.Consumer`.

**Recommended alerts:**

- any `payment.requires_intervention` above 0, for 5 minutes
- `payment.oldest_unresolved_age_seconds` above 30 minutes
- `payment.awaiting_order_outcome` growing for more than 1 hour
- a rising rate of `payment.provider.duration{answer="unknown"}` or `{answer="unavailable"}`
- the outbox backlog (the relay's meter) not draining

**Log events** (6000–6199):

| ID | Level | Event |
|---|---|---|
| 6000 | Information | A payment was created |
| 6010, 6011 | Warning, Error | A write was a deadlock victim; its retries were exhausted |
| 6020 | Debug | A charge or a refund is being sent |
| 6021 | Information | A payment changed status |
| 6022 | Warning | The provider gave no definitive answer: the payment reconciles by key |
| 6023 | Error | The provider adapter threw: the answer is taken as unknown |
| 6024 | Warning | A step failed on the database: the worker resumes it after its lease |
| 6025 | Error | **A payment requires intervention** (section 5) |
| 6040, 6041 | Warning | The worker is disabled; a worker cycle failed |
| 6060 | Warning | A closure names another tenant's payment: no effect |
| 6061 | Information | A closure stopped a charge or started a refund |
| 6062 | Warning | An `OrderConfirmed` did not match a payment |
| 6080 | Warning | The simulator's ledger is unavailable: the provider answers unavailable |
| 6090, 6091 | Error | An unhandled exception; the database was unavailable for a request (`503`) |

No log carries a method token, a key, a provider reference with a customer, a token or a request body.

## 5. Payments that require intervention

A payment stops for an operator in three cases. Error 6025 names it, `payment.requires_intervention` counts it, and `/health/payments` reports `Degraded`.

| `InterventionReason` | Meaning | What to check before a requeue |
|---|---|---|
| `RefundFailed` | Every refund attempt of the round was refused | The provider's refusal codes (`ProviderOperations.FailureCode`). At a real provider this is a business case, such as a closed card. A requeue starts a new round of attempts. |
| `ReconciliationTimedOut` | No definitive outcome within `ReconciliationTimeout` | The provider's own records of the key (`charge-{paymentId}` or `refund-{paymentId}-{n}`). Fix the provider connection or its configuration first. |
| `ProviderContractViolation` | An answer contradicted the recorded operation, for example an accepted charge later not found | The provider's records. **Do not requeue blindly:** decide with the provider what happened to the money. |

**The money is never misreported while a payment waits.** A charge recorded as `Succeeded` stays a success, and no refund is ever recorded without the provider's success.

**Diagnose:**

```sql
SELECT p.Id, p.OrderId, p.Status, p.InterventionReason, p.ResumeStatus, p.OrderOutcome, p.StepStartedAt, p.UpdatedAt
FROM Payments p WHERE p.Status = 'RequiresIntervention';

SELECT Kind, Sequence, IdempotencyKey, Status, FailureCode, SendCount, QueryCount, LastSentAt, LastQueriedAt
FROM ProviderOperations WHERE PaymentId = @paymentId ORDER BY Kind, Sequence;

SELECT Version, FromStatus, ToStatus, Reason, CorrelationId, At FROM PaymentTransitions WHERE PaymentId = @paymentId ORDER BY Version;
```

**Requeue, after the cause is fixed.** One transaction resumes the recorded status with a fresh attempt budget and reconciliation timeout, and appends an audited history record with the operator's name (at most 64 characters) as its correlation. It is idempotent: it changes nothing unless the payment requires intervention, and it returns the number of payments requeued (0 or 1). The tests run exactly this text.

```sql
SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @requeued TABLE ([Version] int, [Status] varchar(32));
UPDATE [Payments]
SET [Status] = [ResumeStatus], [ResumeStatus] = NULL, [InterventionReason] = NULL, [Attempts] = 0,
    [StepStartedAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0), [NextAttemptAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
    [UpdatedAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), 0), [Version] = [Version] + 1, [LeaseOwner] = NULL, [LeaseExpiresAt] = NULL
OUTPUT inserted.[Version], inserted.[Status] INTO @requeued
WHERE [Id] = @paymentId AND [Status] = 'RequiresIntervention';
INSERT INTO [PaymentTransitions] ([PaymentId], [Version], [FromStatus], [ToStatus], [Reason], [CorrelationId], [CausationId], [At])
SELECT @paymentId, [Version], 'RequiresIntervention', [Status], 'OperatorRequeue', @operator, @operator, TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
FROM @requeued;
COMMIT;
SELECT COUNT(*) FROM @requeued;
```

The next worker cycle claims it. **Every provider call is idempotent by its key:** a requeued charge is queried, never charged twice, and a requeued refund round starts with attempt `n + 1` only after attempt `n` definitively failed.

**Manual compensation** (a refund outside the system, for example when the provider refunded by hand): it is not supported in Phase 8. Record it with the provider and keep the payment in `RequiresIntervention`. A future administrative operation must append its own history record. Never update `Payments.Status` to `Refunded` by hand: the history and the events would disagree.

## 6. Unresolved outcomes

`Unresolved` means a charge was sent and its outcome is unknown: a timeout, an `Unavailable` answer, or a crash after the send. The worker queries the provider with the same key, with backoff:

- **Found:** the provider's result is applied.
- **Not found before `payBy`:** the same key is sent again.
- **Not found after `payBy` and the settle time:** the payment fails (`PaymentWindowElapsed`), and nothing was charged.

An unresolved payment of a closed order is refunded at once if it turns out to have succeeded. Nothing needs an operator unless the reconciliation times out (section 5).

## 7. Refunds

A refund starts when a succeeded payment's order closes (`OrderCancelled` or `OrderExpired`), whichever fact arrives first. Each attempt is a provider operation with the key `refund-{paymentId}-{n}`:

- `Unknown` or `Unavailable`: queried by key, and the same key is sent again if not found.
- `Refused`: a new attempt after the backoff, up to `RefundMaxAttempts`.

The order's status never waits for a refund. The customer sees `refund.status` `Pending`, then `Refunded`, at `GET /api/v1/payments/{id}`.

## 8. The outbox and the consumer

- **Outbox backlog** (`/health/outbox` Degraded, the relay's meter): the relay publishes in `Sequence` order and halts on a row it cannot publish, never skipping it. Find the oldest pending row with `SELECT TOP (5) Sequence, EventType, Attempts, LastError FROM OutboxMessages WHERE PublishedAt IS NULL ORDER BY Sequence`. Fix the broker or the topic, and the relay resumes. While the backlog waits, Order learns no results and its orders expire at their deadline; the successes are then refunded once the closures arrive.
- **Dead letters** (`payment.orders.dlt`) keep the original key, bytes and headers, plus `dlt-reason`, `dlt-consumer`, `dlt-source-topic`, `dlt-source-partition` and `dlt-source-offset`:
  - A schema failure is a producer defect: report it to Order, and never edit the message.
  - A `processing-failed` letter is a Payment defect: fix it, then republish the letter's bytes and headers to `order.events`. The inbox deduplicates it if it was in fact applied.
- **Inspect** with `kafka-console-consumer.sh --bootstrap-server <broker> --topic payment.orders.dlt --from-beginning --property print.headers=true`.
- **A transient failure** (SQL Server unavailable, a timeout, a deadlock) blocks the partition and is retried, never dead-lettered.
- **A replay** after an upgrade: stop every instance, reset the group with `kafka-consumer-groups.sh --reset-offsets --group payment.orders --topic order.events --to-datetime <before the change> --execute`, then start. Facts with a record are skipped. Closures are idempotent, so a replay never refunds twice.

## 9. Restarts and recovery

**A restart loses nothing.** Every payment, operation and pending decision is a row with a due time.

- A send is recorded before the call, so a crash after the call is reconciled by query, never resent blindly.
- A step cut off by a shutdown is repeated by any instance after its lease (60 seconds).
- The simulator's ledger is durable, so a reconciliation after a restart finds the charge an earlier process made.

## 10. Migrations and rollback

- Migrations are applied as a deployment step outside Development:

  ```bash
  dotnet tool run dotnet-ef database update --project src/Services/Payment/EnterpriseCommerce.Payment.Infrastructure --startup-project src/Services/Payment/EnterpriseCommerce.Payment.Infrastructure
  ```

  The connection comes from `EC_PAYMENT_DESIGN_CONNECTION` or `--connection`.
- **`Down` refuses** (error 50300) while any payment, processed-event record, recorded closure or unpublished event exists. A rollback never discards money facts.
- The transition history refuses updates and deletes (error 50301).

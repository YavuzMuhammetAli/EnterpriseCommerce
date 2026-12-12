# ADR-040: Notification Service Design

- **Status:** Accepted (2026-12-11, by the project owner, with the Phase 10 plan)
- **Date:** 2026-12-11
- **Phase:** 10 (Notification)
- **Related:**
  - [ADR-002](ADR-002-clean-architecture-per-service.md), [ADR-003](ADR-003-database-per-service.md) and [ADR-011](ADR-011-per-service-data-store-assignment.md): four layers, and Notification's own SQL Server database
  - [ADR-009](ADR-009-selective-cqrs.md) and [ADR-010](ADR-010-no-mandatory-event-sourcing.md): selective CQRS, no event sourcing, no mediator
  - [ADR-013](ADR-013-saga-based-workflow-coordination.md): rule 4 (`OrderConfirmed` is published only after the checkout completed)
  - [ADR-014](ADR-014-logical-tenant-isolation.md): a tenant ID is not proof
  - [ADR-017](ADR-017-token-session-and-protocol-strategy.md): user tokens, `svc-` service clients, local token validation
  - [ADR-018](ADR-018-account-security-tokens-and-security-email-delivery.md): Notification owns email delivery
  - [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md) and [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md): the envelope, the consumer rules and the inbox
  - [ADR-034](ADR-034-payment-service-design.md) and [ADR-038](ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md): the lease technique on database time, and the durable worker
  - [ADR-041](ADR-041-email-provider-port-mailkit-smtp-adapter-and-development-sink.md): the email provider port. [ADR-042](ADR-042-security-email-intake-and-encrypted-transient-content.md): security-email intake. [ADR-043](ADR-043-notification-recipient-resolution.md): recipient resolution. [ADR-044](ADR-044-notification-event-subscriptions.md): event subscriptions.
- **Design and evidence:** [PHASE_10_NOTIFICATION.md](../architecture/PHASE_10_NOTIFICATION.md). **Contract:** [NOTIFICATION_API_CONTRACT.md](../api/NOTIFICATION_API_CONTRACT.md).

## Context

- **Notification is the ninth business service** ([SERVICE_CATALOG.md section 9](../architecture/SERVICE_CATALOG.md#9-notification)). It owns email notification workflows, delivery status, and retry and failure handling. It must not become a place where other services' business rules live.
- **Two sources feed it.** Identity hands over security emails through an authenticated endpoint (ADR-018 section 3, IDENTITY_API_CONTRACT section 4a). Order, Payment and Fulfillment publish events whose expected consumer is Notification (FULFILLMENT_EVENTS.md).
- **No event carries a recipient.** No event carries a customer subject or an address, by design (ADR-023 section 4, ADR-038 section 2). Recipients are resolved through narrow internal contracts (ADR-043).
- **Email is at-least-once at best.** An SMTP server that accepts a message does not prove delivery, and a lost answer after `DATA` leaves the outcome unknown.
- **Owner decisions taken with the Phase 10 plan:** the channel is email only; the provider is SMTP through MailKit (ADR-041); security-email content is stored encrypted and transiently (ADR-042); a merchant "new order" email goes to the tenant's active Owners and Admins with an opt-out (section 7).

## Decision

### 1. Ownership and boundaries

- Notification owns notification records, delivery attempts, preferences, templates and the email provider adapter.
- It owns **no business fact.** It reads an order, an account or a membership only through the internal contracts of ADR-043, at delivery time, and never stores what it reads beyond the bounded template data of section 4.
- It **publishes nothing.** It has no outbox and no `OutboxMessages` table. If an event of Notification's is ever needed, it needs its own ADR.
- It has a customer-facing API (history and preferences) and one internal endpoint (ADR-042). The Gateway routes `/api/v1/notifications/**` only.
- Four projects (Domain, Application, Infrastructure, Api) with the repository's layer rules. No mediator and no generic repository.

### 2. The `Notification` aggregate

One row per email to one recipient. The fields:

| Group | Fields |
|---|---|
| Identity and template | `Id` (version 7 GUID), `Kind` (the template key), `Category`, `Channel` (`Email`, the only value) |
| Keys and tracing | `IdempotencyKey`, `SourceEventId`, `CorrelationId`, `CausationId` |
| Recipient | `TenantId?`, `RecipientSubject?`, `RecipientRole` (`Customer`, `MerchantMember`, `AccountHolder`) |
| Template data | `Reference` (the order number, shown in the history) and `TemplateData`: a bounded, kind-validated set of non-sensitive facts from the event (order number, total, currency, carrier, tracking reference) |
| Rendering | `TemplateVersion`, `Culture` |
| Lifecycle | `Status`, `Attempts`, `NextAttemptAt`, `LeaseOwner`, `LeaseUntil`, `ExpiresAt`, `LastErrorCode`, `ProviderMessageId` |
| Times and concurrency | `CreatedAt`, `SentAt`, `CompletedAt`, a row version |

**Never stored on it:** an email address, a link, a rendered body, a token or a name. Section 5 and ADR-042 say where the two exceptions live.

### 3. The lifecycle

States: `Pending`, `Processing`, `RetryScheduled`, `Sent`, `Failed`, `Suppressed`, `RequiresIntervention`. One transition table in `Notification.Domain` is the only source, and every pair is unit-tested.

- **Start:** `Pending`. A consumer or the intake may also stage a row directly as `Suppressed` (a stale fact, an unknown open-set value that the policy suppresses).
- **`Pending` or `RetryScheduled` to `Processing`:** the lease claim (section 5).
- **From `Processing`:**
  - to `Sent`: the provider **accepted** the message. It is never called `Delivered`: SMTP acceptance is not delivery, and no bounce or complaint feed exists (PHASE_10 section 11).
  - to `RetryScheduled`: a transient failure, with a backoff.
  - to `Failed`: a permanent rejection, retries exhausted, the maximum age passed, or the content expired or unavailable.
  - to `Suppressed`: a preference, an ineligible recipient, a stale fact or a policy rule.
  - to `RequiresIntervention`: a configuration or authentication error, a second ambiguous outcome, or a recipient-contract violation.
- **`Processing` to `Processing`:** another worker claims a row whose lease expired (recovery).
- **Terminal:** `Sent`, `Failed`, `Suppressed`. Nothing leaves a terminal state.
- **`RequiresIntervention` leaves through the operator requeue to `Pending`, or to `Failed` when its maximum age has passed.** A notification past its maximum age (a security email whose content was purged or has expired, or any other kind) is not requeued. The periodic sweep closes it as `Failed` with the code `intervention-expired` and deletes its encrypted content in the same transaction, so one forgotten row cannot keep `/health/delivery` `Degraded` for ever.
- A repeated transition whose target already holds is a no-op.

### 4. Delivery: durable, leased, on database time

- **The row is the work item.** A `BackgroundService` on every instance claims due rows with `UPDATE TOP (n) ... WITH (UPDLOCK, READPAST, ROWLOCK)`. This is the technique of Fulfillment's intake (ADR-038 section 3) and Payment's worker (ADR-034 section 7). No leader exists.
- **Due rows** are `Pending` or `RetryScheduled` rows whose `NextAttemptAt` has passed, **and** `Processing` rows whose `LeaseUntil` has passed. `LeaseOwner` and `LeaseUntil` are set on `SYSUTCDATETIME()`, so clock skew between instances does not matter.
- **Every outcome write is conditional on the lease owner.** A worker that lost its lease discards its result.
- **Parallelism is bounded** by a setting.
- **Accepting a request sends an in-process wake-up** for latency only. Correctness never depends on it.
- **A delivery** is: claim, resolve the recipient (ADR-043), check the preference, render, send through `IEmailSender`, record the attempt and the outcome. **No transaction is open while an HTTP call or an SMTP call runs.**
- **`DeliveryAttempt` is append-only:** `NotificationId`, `Number`, `StartedAt`, `CompletedAt`, `Outcome` (`InFlight`, `Accepted`, `Transient`, `Permanent`, `ConfigurationError`, `Ambiguous`), `ErrorCode`, `DurationMs`, `ProviderMessageId`. An `InFlight` attempt is written before the send, so a crash leaves evidence.

### 5. Retry policy

| Rule | Value |
|---|---|
| Backoff | Starts at 30 seconds, doubles, capped at 30 minutes, with ±20 % jitter |
| Send attempts | At most 8 |
| Maximum age, order and merchant notifications | 24 hours from creation |
| Maximum age, security emails | `min(expiresAtUtc, the purpose's cap)`: 24 hours for `EmailConfirmation`, 1 hour for `PasswordReset` (Identity's maximum configurable reset lifetime). Notification never keeps a security email longer than 24 hours. |
| Resolution outage (Order, Identity or Tenant & Merchant unreachable, `5xx`, timeout, no service token) | Retried with the same backoff. It **consumes no send attempt.** The maximum age still bounds it. |
| Exhausted attempts or passed maximum age | `Failed` |

The backoff exponent counts every deferral, send or resolution. The attempt limit counts sends only.

### 6. Ambiguous outcomes and why not exactly-once

- **Ambiguous** means a timeout or a lost connection after the SMTP `DATA` command was sent, or an `InFlight` attempt found when a lease expired.
- **The first ambiguous outcome** schedules one retry with the **same `Message-ID`**, `<{notificationId}@{senderDomain}>` (ADR-041 section 5). A mail server or client may suppress a duplicate by that ID, but nothing guarantees it.
- **The second ambiguous outcome** goes to `RequiresIntervention`.
- **Delivery is at least once.** A duplicate email is possible after an ambiguous outcome and is documented. Exactly-once delivery to an external system needs the provider's cooperation, which SMTP does not give. The design never claims it.

### 7. Idempotency keys

A unique `IdempotencyKey` deduplicates the notification. The processed-event record (ADR-023 section 7) deduplicates the fact. Neither is a random ID alone.

| Notification | Key |
|---|---|
| Customer | `{template}:{orderId}` |
| Merchant | `merchant-order-received:{orderId}:{subject}` |
| Security | `security:{clientId}:{deliveryId}` |

- A key conflict on insert means the notification exists: the insert is a no-op.
- **A deliberate resend is the operator requeue of the same row, never a new row.** A new row would need a new key and would defeat the deduplication.
- **The merchant fan-out** runs at worker time. A parent row of kind `merchant-order-received` (key `merchant-order-received:{orderId}`, no recipient) is processed in fan-out mode: it asks Tenant & Merchant for the active Owners and Admins (ADR-043 section 4), inserts one child per recipient with the key above, and ends `Suppressed` with the code `fanned-out`. Each child checks the preference and the address on its own.

### 8. Preferences

| Category | Policy |
|---|---|
| `Security` | Mandatory. Cannot be disabled. |
| `OrderUpdates` | Mandatory. Cannot be disabled. |
| `MerchantOrderActivity` | Optional. **On when no row exists.** |

- `NotificationPreference` holds (`Subject`, `Category`, `Enabled`, `UpdatedAt`, a row version). Only an explicit change writes a row.
- **Every change is audited** in the append-only `PreferenceChanges` table: subject, category, old and new value, time and correlation ID.
- A disabled optional category makes the child notification `Suppressed/preference-disabled`, checked at delivery time, so a change takes effect for rows already staged.
- The mandatory categories exist so that the customer can see that they cannot be switched off. A mandatory category refuses a change with `409 category-mandatory`.

### 9. Templates

- Notification owns its templates, versions them, and records the template version and the culture on every notification (PHASE_10 section 8).
- A template is code and content that ship with the service. No user HTML and no template library.

### 10. API

- **Customer history:** `GET /api/v1/notifications` and `GET /api/v1/notifications/{id}`, with `ec-storefront` tokens. The subject comes from the token only. Another subject's notification answers `404`. The view holds kind, status, reference, `createdAt` and `sentAt`. It never shows an address, provider data or a body. Security emails have no subject and are not listed.
- **Preferences:** `GET /api/v1/notifications/preferences` and `PUT /api/v1/notifications/preferences/{category}`, with `ec-storefront` or `ec-merchant` tokens, each through its own scheme. `PUT` requires `If-Match`.
- **Internal:** `POST /internal/v1/security-emails` (ADR-042).
- **Hosting:** a fail-closed fallback policy, RFC 9457 problem details, `X-Correlation-ID`, `no-store`, a 64 KiB body limit, and a fixed-window rate limiter per subject on the public routes (`429` with `Retry-After`). Notification has its own limiter: the Gateway and Identity have one, no other service does.

### 11. Observability

- Health: `/health/live`, `/health/ready` (the database and the provider's configuration validity), `/health/delivery` (`Degraded` on a stale worker, an old backlog, or `RequiresIntervention` above zero) and `/health/consumer` per profile. Only readiness gates traffic, and Kafka is never part of readiness.
- Meter `EnterpriseCommerce.Notification` with low-cardinality labels only.
- Logs use `LoggerMessage` with event IDs 10000 to 10199. **They never carry an address, a link or a body.**

## Consequences

- **Positive:**
  - A notification survives a restart, a provider outage, a duplicate event and a lost lease.
  - Recipients and addresses are never stored, so an account change is honoured at the next attempt and the database holds no mailing list.
  - Idempotency is enforced by a unique key and the processed-event record, not by timing.
  - The service publishes nothing, so it needs no outbox and cannot cascade.
- **Negative:**
  - A duplicate email is possible after an ambiguous outcome.
  - Delivery depends synchronously on Order, Identity and Tenant & Merchant at attempt time. An outage delays emails and, past the maximum age, loses them (a `Failed` row).
  - History, attempts and preference audits have no cleanup until a retention job exists (a production gate, PHASE_10 section 11).
  - Notification is the first service to need its own rate limiter, and it adds a third-party package (ADR-041).

## Alternatives considered

- **Every service sends its own email:** each would need provider credentials, templates, retries and preferences. Rejected (ADR-018 section 3, SERVICE_CATALOG section 9).
- **Put the recipient and the template data into the events:** the customer subject and the address must not travel in Kafka (ADR-023 section 4, ADR-038 section 2). Rejected.
- **Store the resolved address on the notification:** the row would hold personal data for its whole retention, and a changed or disabled account would still receive mail. Rejected for resolution at each attempt.
- **A generic outbox in Notification:** it publishes nothing. Rejected.
- **A `Delivered` state:** SMTP acceptance is not delivery, and bounce and complaint feedback is a production gate. Rejected until that feedback exists.
- **A message-queue or workflow library for the worker:** the table and the lease already give durability, and the repository has the pattern twice. Rejected (no new library category without an ADR).
- **Exactly-once delivery by a deduplication table at the provider:** not possible with SMTP. Rejected as a claim.

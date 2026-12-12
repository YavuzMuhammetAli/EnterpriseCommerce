# Phase 10: Notification

- **Status:** **design accepted 2026-12-11; implementation in progress.** Milestone M0 (this document, five ADRs and the API contract) is the design. Nothing below is implemented until its milestone is recorded in section 1. **Not CI-verified and not production-verified** (section 11).
- **Decisions:** [ADR-040](../decisions/ADR-040-notification-service-design.md) (the Notification service), [ADR-041](../decisions/ADR-041-email-provider-port-mailkit-smtp-adapter-and-development-sink.md) (the email provider port, the MailKit adapter, the development sink), [ADR-042](../decisions/ADR-042-security-email-intake-and-encrypted-transient-content.md) (security-email intake, encrypted transient content, the retirement of Identity's development sink), [ADR-043](../decisions/ADR-043-notification-recipient-resolution.md) (recipient resolution through three internal endpoints), [ADR-044](../decisions/ADR-044-notification-event-subscriptions.md) (the three consumers, the matrix, the stale-fact rule). Owner decisions taken with the plan: the provider is SMTP through MailKit; security-email content is stored encrypted and transiently; the merchant "new order" email goes to active Owners and Admins with an opt-out; Identity's `DevMailSink` is removed after the end-to-end tests pass.
- **Contracts:** [NOTIFICATION_API_CONTRACT.md](../api/NOTIFICATION_API_CONTRACT.md). No new event contract: Notification publishes nothing. The three internal endpoints of other services (ADR-043) are added to [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md), [IDENTITY_API_CONTRACT.md](../api/IDENTITY_API_CONTRACT.md) and [TENANT_MERCHANT_API_CONTRACT.md](../api/TENANT_MERCHANT_API_CONTRACT.md) as they are implemented.
- **Operations:** `docs/operations/NOTIFICATION_OPERATIONS.md` (configuration, health, metrics, the operator requeue, dead letters, provider outage, credential rotation, production activation). **Written in M8.**

## 1. Scope

| Delivered when | What |
|---|---|
| M0 (this document) | The design documents and the API contract |
| M1 to M10 | Everything in the table below. Each milestone is audited before the next starts, and none is recorded as delivered here until it is committed. |

| Item | Where | Milestone |
|---|---|---|
| The Notification service: four layers, its own SQL Server database `NotificationDatabase`, the `Notification` aggregate with its append-only attempts, the state machine, the retry and ambiguity policy, the preference policy | `src/Services/Notification` | M1, M2, M3 |
| The durable, leased delivery worker, Data Protection of security-email content and its purge | `src/Services/Notification` | M3 |
| The email provider port, the MailKit SMTP adapter, the development sink guard, the `en` and `tr` templates | `src/Services/Notification` | M4 |
| Order's notification-context endpoint, Tenant & Merchant's notification-recipients endpoint, Notification's service clients, the three consumers, their topics | `src/Services/Order`, `src/Services/TenantMerchant`, `src/Services/Notification`, `deploy` | M5 |
| Identity's notification-address endpoint and `expiresAtUtc`, Notification's security-email endpoint, the development key tool; a new Identity-to-Notification end-to-end project; then, in a separate commit, the removal of Identity's `DevMailSink` | `src/Services/Identity`, `src/Services/Notification`, `tests/EndToEnd`, `deploy`, `.github` | M6 |
| The customer's history and the preference endpoints, ownership, `If-Match`, rate limiting | `src/Services/Notification` | M7 |
| The Gateway route, deployment documentation, the operations runbook | `src/Gateway`, `deploy`, `docs/operations` | M8 |
| The checkout end-to-end suite extended with a Notification host, and opt-in measurements | `tests/EndToEnd`, `tests/Notification` | M9 |
| The final audit and the updates of the consolidated documents | `docs` | M10 |

**Not in scope** (section 12): other channels (SMS, push, an in-app center), invitation emails, refund emails, a per-recipient language, delivered/bounce/complaint tracking, password-changed and new-device notices.

**The milestones:** M0 design (this document, ADR-040 to ADR-044, the API contract), M1 foundation, M2 domain and application, M3 persistence and the delivery worker, M4 the email adapter and templates, M5 recipient endpoints and consumers, M6 the security-email path and the retirement of Identity's sink, M7 customer API, M8 Gateway, deployment and operations, M9 end-to-end tests and measurements, M10 final audit.

## 2. Findings that shaped the design

Read from the accepted ADRs, the contracts and the code before any design decision.

**Identity**

- **The handover exists and nobody serves it.** `NotificationSecurityEmailDispatcher` (`src/Services/Identity/EnterpriseCommerce.Identity.Infrastructure/SecurityEmails`) calls `POST /internal/v1/security-emails` ([IDENTITY_API_CONTRACT.md section 4a](../api/IDENTITY_API_CONTRACT.md#4a-outbound-security-email-handover-to-notification-internal), [ADR-018](../decisions/ADR-018-account-security-tokens-and-security-email-delivery.md) section 3). Identity therefore cannot start outside Development: `SecurityEmailSetup` requires `Identity:Notification:*`.
- **What Identity sends:** `deliveryId`, `purpose` (`EmailConfirmation` or `PasswordReset`), `recipient`, `link`, and an `Idempotency-Key` equal to the delivery ID. It uses the scope `svc.notification.security-email` and the client `svc-identity`.
- **How Identity reads the answer:** `2xx` and `409` mean accepted. `401`, `408`, `429` and `5xx` are retried. Other `4xx` are permanent. It mints the token after the claim and retries up to three times with the same link. Its `Sent` status means "accepted by Notification". This is why a mismatching repeat must answer `422` and never `409` (ADR-042 section 3).
- **`svc-identity` is not registered** in `deploy/dev/bff-dev-keys.cs`.
- **No locale is stored anywhere.** No user profile, token claim or request carries a language.
- **No endpoint returns an address by subject.** The email-verification endpoint answers a verdict only ([IDENTITY_API_CONTRACT.md section 2.13](../api/IDENTITY_API_CONTRACT.md#213-account-email-verification-internal); [ADR-021](../decisions/ADR-021-merchant-invitations-and-membership-administration.md) section 2 rejected the alternative).
- **The development sink replaces the dispatcher.** In a Debug build, in Development, with an explicit flag, Identity registers the sink instead of the Notification adapter (`SecurityEmailSetup.cs`, [ADR-018](../decisions/ADR-018-account-security-tokens-and-security-email-delivery.md) section 4).

**Events**

- **No event carries a subject or an address.** `OrderConfirmed` v1 has `orderNumber`, `status`, `total`, `paymentId`, `confirmedAtUtc`, `orderVersion`, and the envelope's `tenantId` and `aggregateId` ([ORDER_EVENTS.md](../events/ORDER_EVENTS.md), [ADR-023](../decisions/ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md) section 4, [ADR-038](../decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md) section 2).
- **No Order event exists for `CheckoutFailed` or a declined payment.** The only decline signal is `PaymentFailed` with reason `Declined` ([PAYMENT_EVENTS.md](../events/PAYMENT_EVENTS.md); [ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md) section 4: a decline ends the order).
- **`PaymentSucceeded` may be followed by a refund** when the order already closed ([ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md) section 6), and **no refund event exists.**
- **`ShipmentDispatched`** carries `carrierName` and a nullable `trackingReference`. **`FulfillmentDelivered`** is the merchant's claim. **`FulfillmentCancelled` is defensive:** it cannot occur today ([FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md), [ADR-038](../decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md) section 5).
- **`OrderCancelled` is customer-initiated only** ([ORDER_EVENTS.md](../events/ORDER_EVENTS.md)).
- **Fulfillment's events name Notification** as the expected first consumer ([FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md), [PHASE_9_FULFILLMENT.md section 10](PHASE_9_FULFILLMENT.md#10-deferred)).

**Other services**

- **Order's snapshot endpoint is not reusable.** It answers `Confirmed` orders only and is scoped to `svc-fulfillment` ([ADR-038](../decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md) section 1). A decline email concerns an order that never confirmed.
- **Tenant & Merchant has no internal member listing.** Memberships store only a `SubjectId`. The one internal endpoint answers a verdict for one subject ([ADR-025](../decisions/ADR-025-merchant-authorization-through-tenant-merchant-membership-verification.md)).

**Messaging building block** (`src/BuildingBlocks/EnterpriseCommerce.BuildingBlocks.Messaging`, [ADR-033](../decisions/ADR-033-order-integration-events-and-the-inbox-consumer.md), [ADR-036](../decisions/ADR-036-payment-events-and-multiple-inbox-consumers.md) section 4)

- A service implements `IIntegrationEventHandler<TContext>`, registered with `AddInboxEventHandler` and `AddSqlServerInboxConsumer`. There is one topic per profile, and the dead-letter topic is `{group}.dlt`.
- **A consumer-only service must bind `KafkaOptions` itself,** or its consumer is silently disabled.
- **A replayed old fact must not trigger a side effect by default** ([docs/events README](../events/README.md), "Side effects of old facts"; [ADR-023](../decisions/ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md) section 7).

**Infrastructure and tooling**

- **No email or templating package exists** in `Directory.Packages.props`.
- **No per-service rate limiter exists.** Only the Gateway and Identity have one.
- **No documentation link validator exists** in the repository.
- **Compose holds infrastructure only** and the repository has no Dockerfile. Services start with `dotnet run`. The `mailsink` profile (Mailpit) serves Notification's development sink (Identity's own sink was retired).
- **Next numbers:** the next ADR is 040 (the highest is ADR-039). The next development ports are 7109 and 5109 (Fulfillment holds 7108). `LoggerMessage` event IDs 10000 to 10199 are reserved for Notification.
- **Notification's store is SQL Server** ([PROJECT_DECISIONS.md section 6](PROJECT_DECISIONS.md#6-data-ownership-and-database-mapping), [ADR-011](../decisions/ADR-011-per-service-data-store-assignment.md)).

## 3. The notification lifecycle

```mermaid
stateDiagram-v2
    [*] --> Pending: staged by a consumer or the intake
    [*] --> Suppressed: staged as stale-fact or policy
    Pending --> Processing: lease claim
    RetryScheduled --> Processing: lease claim (due)
    Processing --> Processing: lease expired, another worker claims
    Processing --> Sent: provider accepted
    Processing --> RetryScheduled: transient failure, resolution outage, first ambiguous
    Processing --> Failed: permanent, attempts exhausted, max age, content gone
    Processing --> Suppressed: preference, ineligible recipient, fan-out done
    Processing --> RequiresIntervention: configuration error, second ambiguous, contract violation
    RequiresIntervention --> Pending: operator requeue
    RequiresIntervention --> Failed: maximum age passed (intervention-expired)
    Sent --> [*]
    Failed --> [*]
    Suppressed --> [*]
```

The transition table in `Notification.Domain` is the only source, and every pair is unit-tested. The rules (ADR-040 section 3):

- the terminal states are `Sent`, `Failed` and `Suppressed`, and nothing leaves them;
- **`Sent` means the provider accepted the message,** never "delivered";
- `RequiresIntervention` leaves through the operator requeue to `Pending`, or to `Failed` (`intervention-expired`) once its maximum age has passed, by the periodic sweep, which also deletes its encrypted content; a notification past its maximum age is not requeued;
- a repeated transition whose target already holds is a no-op;
- every outcome is written conditionally on the lease owner, so a worker that lost its lease changes nothing;
- the append-only `DeliveryAttempts` record each send, with an `InFlight` attempt written before the send.

**The flow**

```mermaid
sequenceDiagram
    participant K as Kafka
    participant N as Notification consumer
    participant W as Notification worker
    participant O as Order
    participant I as Identity
    participant S as SMTP provider
    K-->>N: OrderConfirmed (inbox)
    N->>N: stage Notification rows with the processed-event record
    W->>W: claim a due row (lease on database time)
    W->>O: GET notification-context (svc-notification)
    O-->>W: customerSubject, tenantId, orderNumber, total
    W->>I: GET notification-address (svc-notification)
    I-->>W: Deliverable and the address
    W->>W: check preference, render the template in memory
    W->>S: send (Message-ID from the notification ID)
    S-->>W: accepted
    W->>W: record the attempt, Sent
```

## 4. The notification matrix

| Event (topic, group) | Recipient | Template | Category and policy |
|---|---|---|---|
| `POST /internal/v1/security-emails` (`EmailConfirmation`, `PasswordReset`) | The address Identity gives | `account-confirmation`, `password-reset` | `Security`, mandatory |
| `OrderConfirmed` (`order.events`, `notification.orders`) | The customer (Order's context, then Identity's address) | `order-confirmed` (also the payment receipt) | `OrderUpdates`, mandatory |
| `OrderConfirmed` (same consumer) | The active Owners and Admins of the tenant (Tenant & Merchant's list, then Identity's address) | `merchant-order-received` | `MerchantOrderActivity`, **optional, on by default** |
| `OrderExpired` | The customer | `order-expired` | `OrderUpdates`, mandatory |
| `PaymentFailed` with `Declined` (`payment.events`, `notification.payments`) | The customer | `payment-declined` | `OrderUpdates`, mandatory |
| `ShipmentDispatched` (`fulfillment.events`, `notification.fulfillments`) | The customer | `shipment-dispatched` | `OrderUpdates`, mandatory |
| `FulfillmentDelivered` | The customer | `order-delivered` ("the merchant reports delivery") | `OrderUpdates`, mandatory |
| `FulfillmentCancelled` | The customer | `fulfillment-cancelled` | Defensive, mandatory |

**Deliberately not sent** (ADR-044 section 3):

| Event or value | Why |
|---|---|
| `PaymentSucceeded` | `OrderConfirmed` is the authoritative success ([ADR-013](../decisions/ADR-013-saga-based-workflow-coordination.md) rule 4). A late success is refunded ([ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md) section 6), so a separate email could contradict the order. |
| `PaymentFailed` with `PaymentWindowElapsed` or `OrderClosed` | `OrderExpired` already covers these. |
| `PaymentFailed` with an unknown reason | Unknown open-set values fail closed: a Warning and no email. |
| `OrderCancelled` | The customer cancels it themselves in the same session. |
| `OrderAwaitingPayment`, `FulfillmentCreated`, `TenantCreated` | Intermediate or unrelated facts. |

**The stale-fact rule.** If the envelope's `occurredAtUtc` is older than `Notification:Consumers:MaxFactAge` (default 72 hours), the notification is recorded as `Suppressed` with the code `stale-fact` and never sent. This satisfies the replay rule.

**Idempotency keys** (ADR-040 section 7): `{template}:{orderId}` for the customer, `merchant-order-received:{orderId}:{subject}` for a merchant child, `security:{clientId}:{deliveryId}` for a security email. The processed-event record deduplicates the fact, and the unique key deduplicates the notification. **An intentional resend is the operator requeue of the same row, never a new row.**

## 5. Recipient resolution and data minimization

**What is stored where**

| Data | Where | Notes |
|---|---|---|
| Notification identity, kind, category, status, times, attempt counters, error codes, `ProviderMessageId` | `Notifications` | Never an address, a link or a body |
| `RecipientSubject`, `TenantId` | `Notifications` | A pseudonymous ID, needed for the history, the preference check and the isolation check |
| `Reference` (order number) and `TemplateData` | `Notifications` | A bounded, kind-validated set: order number, total, currency, carrier name, tracking reference. No line, no address, no name. |
| The security-email recipient and link | `ProtectedContents`, encrypted | Transient: deleted at the terminal state or at expiry (ADR-042 section 4) |
| Delivery attempts | `DeliveryAttempts` | Outcome, error code, duration, provider message ID |
| Preferences and their audit | `NotificationPreferences`, `PreferenceChanges` | Subject, category, value |
| Processed events | `ProcessedEvents` | The inbox record (consumer, event ID) |

**What is never stored:** an email address of a customer or a merchant member, a rendered body, a raw token, a name, a shipping address (none exists), card data (none exists), a user's access token.

**Per-attempt address resolution** (ADR-043 section 4). At each delivery attempt the worker resolves what it needs, uses it in memory and discards it:

1. Order's `notification-context` for the order: `customerSubject` and `tenantId`, cross-checked against the event's `tenantId`.
2. Identity's `notification-address` for the subject: the address only for an `Active` account with a confirmed email. Otherwise the notification is `Suppressed` with `recipient-ineligible`.
3. For the merchant fan-out, Tenant & Merchant's `notification-recipients`, then step 2 for each child.

A changed or disabled account is therefore honoured at the next attempt, and a leak of Notification's database exposes subjects and order numbers, not addresses.

**The merchant fan-out.** A parent row `merchant-order-received:{orderId}` has no recipient. The worker processes it in fan-out mode: it asks Tenant & Merchant for the active Owners and Admins of the active tenant, inserts one child per subject with a unique key, and ends the parent as `Suppressed` with the code `fanned-out`. Each child checks the preference and the address on its own attempt. `MerchantStaff` is not a recipient.

**Why Identity returns an address now.** [ADR-021](../decisions/ADR-021-merchant-invitations-and-membership-administration.md) chose a verdict for Tenant & Merchant, which already held the address. Notification holds none and cannot send without one. The exception is limited to `svc-notification`, to `Active` and confirmed accounts, to `no-store` answers and to a never-logged address (ADR-043 section 2).

## 6. Delivery guarantees

- **At least once, never exactly once.** A duplicate email is possible after an ambiguous outcome and is documented. SMTP gives no way to make delivery to an external system exactly once.
- **Leases on database time.** A worker on every instance claims due rows with `UPDATE TOP (n) ... WITH (UPDLOCK, READPAST, ROWLOCK)`, setting `LeaseOwner` and `LeaseUntil` from `SYSUTCDATETIME()`. The technique is Fulfillment's intake (`IntakeClaimStore`, ADR-038 section 3). It also claims `Processing` rows whose lease passed, and an `InFlight` last attempt then counts as ambiguous. Every outcome write is conditional on the lease owner. No transaction is open during an HTTP or SMTP call. A wake-up signal after an accepted request is for latency only.
- **Retry policy**

  | Rule | Value |
  |---|---|
  | Backoff | 30 seconds, doubling to a 30-minute cap, ±20 % jitter |
  | Send attempts | At most 8 |
  | Maximum age, order and merchant notifications | 24 hours |
  | Maximum age, security emails | `min(expiresAtUtc, cap)`: 24 hours for `EmailConfirmation`, 1 hour for `PasswordReset` (Identity's maximum configurable reset lifetime; Notification never keeps a security email longer than 24 hours, although Identity may configure a longer confirmation lifetime) |
  | Resolution outage | Same backoff, no send attempt consumed, bounded by the maximum age |

- **Ambiguous outcomes.** A timeout or a lost connection after SMTP `DATA`, or an `InFlight` attempt found at lease recovery, retries **once** with the same `Message-ID` `<{notificationId}@{senderDomain}>`. The second ambiguous outcome is `RequiresIntervention`.
- **Error classification** is in ADR-041 section 4: connect failures and `4xx` are transient, recipient `5xx` is permanent, `535` and `5.7.x` and TLS failures are configuration errors, and a timeout after `DATA` is ambiguous.
- **Why not exactly-once:** an SMTP server that accepted a message may still fail to relay it, and a server that lost the connection may have accepted it. Without the provider's cooperation a duplicate cannot be ruled out, so the design reduces it (the unique key, the deterministic `Message-ID`, one retry for an ambiguous outcome) and documents it.
- **`Sent` is acceptance.** Without a bounce and complaint feed (section 11) no state claims delivery.

## 7. Security-email intake and the Identity migration

**The contract.** `POST /internal/v1/security-emails` implements IDENTITY_API_CONTRACT section 4a and [NOTIFICATION_API_CONTRACT.md section 6](../api/NOTIFICATION_API_CONTRACT.md#6-the-security-email-endpoint-internal) (ADR-042). Audience `notification-api`, scope `svc.notification.security-email`, the allow-list `Notification:SecurityEmails:AllowedClientIds` (empty by default, `svc-` only). Body of at most 8 KiB. `Idempotency-Key` equals `deliveryId`. The link must be an absolute `https` URL in `Notification:SecurityEmails:AllowedLinkOrigins` with the purpose's path. `202` for a new key, `200` for a repeat with the same content, `422 idempotency-key-reuse` for different content, never `409`. Nothing of the recipient, the link or the body is logged.

**Encrypted transient content.** The recipient and the link are the only credential and personal data Notification holds. They live in the separate table `ProtectedContents`, encrypted with ASP.NET Core Data Protection (purpose `Notification.SecurityEmailContent.v1`, a persisted key ring following Identity's `DataProtectionSetup`). The row is deleted in the transaction of the terminal transition, or by a sweep at `ExpiresAt`. Lost keys leave a `Failed` notification with the code `content-unavailable`, and the user requests a new email.

**The optional `expiresAtUtc`.** Section 4a gains one optional member: the token's expiry. Identity's processor sends it (`SecurityEmailMessage` gains `ExpiresAt`).

**Rollout and rollback**

- **Rollout order outside Development:** Notification first, then Identity. The allow-list entry for `svc-identity` and Identity's `Identity:Notification:*` are deployment settings.
- **Rollback:** Identity's handover fails as transient, no `Sent` is recorded, the user's response stays neutral, and the user requests a new email. No credential is lost, because none lives outside Notification's encrypted window.

**Retirement of Identity's `DevMailSink`** (ADR-042 section 7), in its own commit, after the end-to-end project `EnterpriseCommerce.SecurityEmail.EndToEndTests` passes:

| Removed | Kept or replaced |
|---|---|
| The project `EnterpriseCommerce.Identity.DevMailSink`, its Debug-only reference, the `#if DEBUG` registration, the `Identity:DevelopmentMailSink` guard and its `DevelopmentAdapterTests` entries | The Compose `mailsink` profile (Mailpit), now serving Notification |
| The CI publish step that checks for `*DevMailSink*` | Replaced by an architecture test (no committed settings file selects `DevelopmentSink` or brings back `Identity:DevelopmentMailSink`) and a CI publish check (no `*MailSink*` assembly and no `DevelopmentSink` or `DevelopmentMailSink` in the published settings of Notification and Identity) |
| | ADR-018's status line, CLAUDE.md and the deploy README are updated |

**Why Identity and Notification can never both deliver one accepted request:** after a `2xx` or `409` Identity records `Sent` and never resends (reconciliation never resends and never mints a token); Identity registers exactly one dispatcher, and after the retirement only the Notification one exists; a second delivery of the same `deliveryId` is deduplicated by `security:{clientId}:{deliveryId}`.

**E3 stays deferred.** The opaque-reference handoff is not part of Phase 10, so the E3 row of [PROJECT_DECISIONS.md section 13](PROJECT_DECISIONS.md#13-explicitly-deferred-decisions) is unchanged.

## 8. Templates and localization

- **Templates are owned and versioned by Notification.** They are embedded resources named `Templates/{key}/v{n}/{culture}.{subject|txt|html}`, in the cultures `en` and `tr`.
- **The template keys:** `account-confirmation`, `password-reset`, `order-confirmed`, `merchant-order-received`, `order-expired`, `payment-declined`, `shipment-dispatched`, `order-delivered`, `fulfillment-cancelled`.
- **The renderer** is a small component of Notification: placeholders `{{name}}`, every value HTML-encoded with `HtmlEncoder.Default` in the HTML part. **No template library and no user HTML.**
- **A unit test fails** for an unknown or a missing placeholder, and checks that every template exists in both cultures and in the same version.
- **Links are inserted only into security emails,** and only after the validation of ADR-042 section 2.
- **The notification records the template version and the culture it used,** so a later template change does not rewrite history.
- **The culture is `Notification:Templates:DefaultCulture`** (`en`). **No locale source exists** (section 2), so a per-recipient language is future work (section 12). The `tr` templates exist so that the structure and the fallback are tested, and are used when the default culture is `tr`.
- **Wording rules:** `order-delivered` says the merchant reports delivery (it is the merchant's claim); `shipment-dispatched` shows a tracking reference only when present and does not call it proof of delivery; no template claims an order of emails.

## 9. Data classification and retention

| Data item | Classification | Where stored | Retention and purge | Production gate |
|---|---|---|---|---|
| Security-email recipient and link | Credential and personal data | `ProtectedContents`, encrypted | Deleted with the terminal transition, or at `ExpiresAt` (a sweep). **Implemented.** | A shared Data Protection key store and certificate |
| Customer and merchant email address | Personal data | **Not stored** (resolved per attempt) | None needed | None |
| `RecipientSubject`, `TenantId` | Pseudonymous identifier | `Notifications` | Policy below | Retention job |
| Order number, total, currency, carrier, tracking reference (`Reference`, `TemplateData`) | Business data, low sensitivity | `Notifications` | Policy below | Retention job |
| Notification status, times, error codes, `ProviderMessageId` | Operational | `Notifications` | Policy below | Retention job |
| Delivery attempts | Operational | `DeliveryAttempts` (append-only) | Policy below | Retention job |
| Preferences | Personal preference | `NotificationPreferences` | Kept while the subject exists | Account-deletion handling when Identity defines it |
| Preference changes | Audit | `PreferenceChanges` (append-only) | Policy below | Retention job |
| Processed events | Technical | `ProcessedEvents` | At least the topic's retention plus the replay window, and not less than 30 days, cleaned by age ([docs/events README](../events/README.md)) | The block's cleanup |
| Rendered bodies | Not stored | None | None | None |
| Logs and metrics | Operational | The log sink | Never an address, link, body or token. Event IDs 10000 to 10199. | Observability phase |

**The retention policy for notifications, attempts and preference audits** is documented here and **not implemented in Phase 10** (a production gate, section 11). Proposal, to be confirmed by the owner before production: notifications and attempts 12 months after `CompletedAt`, preference changes 24 months. Sent security-email notifications carry no content after the terminal state, so their rows hold only the metadata above.

## 10. Deviations from the prompt

Differences between the Phase 10 prompt and the approved plan, decided by the owner or forced by the repository's conventions:

- **The phase document is `docs/architecture/PHASE_10_NOTIFICATION.md`,** not `docs/PHASE_10_NOTIFICATION.md`. Every phase document lives in `docs/architecture/PHASE_*.md`, so the repository convention wins.
- **No `PaymentSucceeded` email.** `OrderConfirmed` is the authoritative success, and a late success is refunded, so a separate email could contradict the order (ADR-044 section 3).
- **No `Delivered` state.** The provider's acceptance is the last fact known. A delivered, bounced or complained state needs a provider feedback channel (a production gate). The state is `Sent`.
- **No per-recipient locale.** No source of a language exists. The default culture applies.
- **A per-service rate limiter is new.** The Gateway and Identity have one, and no business service does. Notification adds its own on the public routes.
- **The document-link validation is an ad-hoc check, not committed tooling.** No validator exists in the repository. The final audit runs a scratchpad script and does not commit it.
- **Notification's development sink is the production adapter with a flag,** not a separate Debug-only project like Identity's (ADR-041 section 8).
- **Security-email content is stored, encrypted and transiently,** which corrects the wording "never persists" in SERVICE_CATALOG section 9 (ADR-042 section 5).
- **No Compose API container and no Dockerfile.** Compose holds infrastructure only, so Notification follows the convention: `dotnet run` on 7109 and 5109, its own `NotificationDatabase` on the shared `sqlserver` container, and its topics in `kafka/topics.txt`.
- **Invitation emails are deferred** by owner decision. The merchant "new order" email is in scope.

## 11. Production readiness gates

| Gate | Why |
|---|---|
| An SMTP provider account and credentials, sender domain verification, SPF, DKIM and DMARC | Without them mail is rejected or filtered, and the sender is spoofable |
| Bounce and complaint feedback (webhooks or a feed) | No `Delivered` state exists without it, and bounces would keep being retried to dead addresses |
| A shared Data Protection key store and certificate, with a rotation procedure | Instances must decrypt each other's `ProtectedContents`. Lost keys fail pending security emails. |
| Retention jobs for notifications, attempts and preference audits | The policy is documented (section 9) and not implemented |
| Alerts on `RequiresIntervention`, the oldest pending age and the consumers' dead letters | No exporter is wired yet (observability phase) |
| Production Kafka TLS and replication for the three consumer groups and their dead-letter topics | Local values only |
| A distributed rate limiter, or the Gateway's, in front of the public routes | The per-service limiter counts per instance |
| The rollout order: Notification before Identity outside Development | Identity refuses to start without Notification's address |
| Operated allow-lists for `svc-notification` at Order, Identity and Tenant & Merchant, and for `svc-identity` at Notification | All are empty in committed configuration |
| A privacy review of Identity returning an address to `svc-notification` | A deliberate, narrow exception to "verdict, never address" |
| CI verification of every suite, including the end-to-end projects | Pending the owner's push |

**Rollback:** if Notification is removed or down, Identity's handover fails as transient. No `Sent` is recorded, and the user re-requests the email.

## 12. Deferred

- Invitation emails (Tenant & Merchant's handoff)
- A per-recipient locale
- Password-changed and new-device notices
- Refund emails (no refund events exist)
- An in-app notification center, SMS and push
- Delivered, bounced and complained states
- E3, the opaque-reference security-email handoff
- A merchant's own notification history
- Digest or batched emails

## 13. Test evidence

*(filled in M9 and M10)*

## 14. Measurements

*(filled in M9)*

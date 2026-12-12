# Phase 10: Notification

- **Status:** **implemented 2026-12-12** (design accepted 2026-12-11; milestones M0 to M10 complete), **tested locally** against SQL Server 2022, Kafka and a scripted SMTP server, including the security-email and checkout end-to-end suites (section 13). **Not CI-verified, not production-verified, and no real SMTP provider was ever contacted** (section 11).
- **Decisions:** [ADR-040](../decisions/ADR-040-notification-service-design.md) (the Notification service), [ADR-041](../decisions/ADR-041-email-provider-port-mailkit-smtp-adapter-and-development-sink.md) (the email provider port, the MailKit adapter, the development sink), [ADR-042](../decisions/ADR-042-security-email-intake-and-encrypted-transient-content.md) (security-email intake, encrypted transient content, the retirement of Identity's development sink), [ADR-043](../decisions/ADR-043-notification-recipient-resolution.md) (recipient resolution through three internal endpoints), [ADR-044](../decisions/ADR-044-notification-event-subscriptions.md) (the three consumers, the matrix, the stale-fact rule). Owner decisions taken with the plan: the provider is SMTP through MailKit; security-email content is stored encrypted and transiently; the merchant "new order" email goes to active Owners and Admins with an opt-out; Identity's `DevMailSink` is removed after the end-to-end tests pass.
- **Contracts:** [NOTIFICATION_API_CONTRACT.md](../api/NOTIFICATION_API_CONTRACT.md). No new event contract: Notification publishes nothing. The three internal endpoints of other services (ADR-043) are added to [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md), [IDENTITY_API_CONTRACT.md](../api/IDENTITY_API_CONTRACT.md) and [TENANT_MERCHANT_API_CONTRACT.md](../api/TENANT_MERCHANT_API_CONTRACT.md) as they are implemented.
- **Operations:** `docs/operations/NOTIFICATION_OPERATIONS.md` (configuration, health, metrics, the operator requeue, dead letters, provider outage, credential rotation, production activation). Written in M8.

## 1. Scope

| Delivered when | What |
|---|---|
| M0 (this document) | The design documents and the API contract |
| M1 to M10 | Everything in the table below, **all implemented** (2026-12-12). Each milestone was audited before the next started. M10 is the final audit and the update of the consolidated documents. |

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
| A real-provider run: the SMTP adapter has only met the scripted fake server (and, opt-in, Mailpit); STARTTLS, authentication, rate limits, provider timeouts and rejections are unverified | The adapter's classification of real provider replies is a design, not an observation |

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

**Follow-ups noticed during the audit (not Phase 10 defects):**

- The other services' `Program.cs` end with `await app.RunAsync()`. The race fixed for Notification in commit `92fab5d` (the host is disposed as soon as a start fails, while a test host factory still reads its services, so a refused start surfaced as an `ObjectDisposedException` instead of its configuration error) may exist there too. Only Notification was changed; the others stay as they are until a test shows the symptom.
- Mailpit's two tests of `Notification.IntegrationTests` (`EC_TEST_MAILPIT`, Compose profile `mailsink`) are opt-in and are not part of CI. Section 13 records whether the final audit ran them.

## 13. Test evidence

**Measured 2026-12-12, in the Linux container `mcr.microsoft.com/dotnet/sdk:10.0.301` on the Compose network, against the Compose SQL Server 2022 (`2022-CU27-GDR2`) and Kafka 4.4.0 (one broker, KRaft), with `EC_REQUIRE_INFRA_TESTS=true`, `EC_TEST_SQLSERVER`, `EC_TEST_KAFKA` and, for the broker-restart test, `EC_TEST_KAFKA_RESTART_CONTAINER=enterprisecommerce-kafka-1` (the container had the Docker socket and Docker's static CLI).** `dotnet build EnterpriseCommerce.sln -c Release` ended with 0 warnings and 0 errors. **Not CI-verified:** these are local results, and the whole-solution run is the final audit's (M10).

| Project | Passed | Failed | Skipped | What it holds |
|---|---|---|---|---|
| `Notification.UnitTests` | 890 | 0 | 0 | The domain (lifecycle, transitions, policies, template data), the application use cases (intake, staging, delivery processor, queries, preferences), the renderer, the options and health, the event handlers' validation against the committed schemas, the three service clients |
| `Notification.IntegrationTests` | 245 | 0 | 9 | The real host on a real database: persistence, constraints and migrations; the claim and the leased worker; the SMTP adapter and the worker against the scripted fake server; encrypted content; the security-email endpoint; the history and preference endpoints; the three consumers and the inbox on the real broker; **the broker-restart outage test (M9)** |
| `Checkout.EndToEndTests` | 31 | 0 | 1 | The existing Order, Payment and Fulfillment scenarios (18) and **13 Notification scenarios (M9)**; the skipped one is the opt-in checkout measurement |
| `ArchitectureTests` | 620 | 0 | 0 | The layer, ownership and messaging rules, including that MailKit and the SMTP adapter stay in Notification's Infrastructure |

The nine skipped tests of `Notification.IntegrationTests` are the seven opt-in measurements (section 14) and the two Mailpit tests, which need the `mailsink` profile (`EC_TEST_MAILPIT`); they were **not run** in the milestone runs.

**The final audit (M10, 2026-12-12)** ran every test project of the solution in the same container with `EC_REQUIRE_INFRA_TESTS=true` (SQL Server and Kafka together with the `mailsink` profile; MongoDB, then the cache and session Redis, in later groups to fit the Docker VM's 3.8 GiB), including the Mailpit tests (`EC_TEST_MAILPIT=mailpit:1025`: 247 passed, 7 skipped, the seven measurements) and the Playwright browser tests (18 passed in Chromium, Firefox and WebKit). All 27 test projects passed with no failures; the only skipped tests are the opt-in measurements. Still **not CI-verified**. No real SMTP provider was ever contacted: every send went to the scripted fake server (`FakeSmtpServer`), so provider behavior is a production gate (section 11).

**The counterpart tests in the other services** (the three internal endpoints of ADR-043 and the Identity migration), run now by class: Order's notification context 21 passed; Tenant & Merchant's notification recipients 21 passed (integration) and 4 passed (the handler); Identity's notification address 2 passed (API), 6 passed (the decision) and 2 passed (the dispatcher payload); Identity's security-email delivery 11 passed (integration) and 18 passed (the application). None failed or was skipped. The Gateway's integration tests (164 passed) hold the Notification route. The rest of those projects ran in their own milestones and are re-run whole by M10.

### What each milestone verified

| Milestone | Verified by |
|---|---|
| M1 foundation | `HostTests`, `SecurityConfigurationTests`, the architecture rules |
| M2 domain and application | `NotificationLifecycleTests`, `NotificationTransitionTests`, `PolicyTests`, `AcceptSecurityEmailTests`, `NotificationStagerTests`, `DeliveryProcessorTests`, `QueriesAndPreferencesTests` |
| M3 persistence and the worker | `MigrationTests`, `ConstraintTests`, the store tests, `DeliveryClaimStoreTests`, `DeliveryWorkerTests`, `InterventionExpiryTests`, `OperatorRequeueTests`, `SecurityContentProtectionTests` |
| M4 email adapter and templates | `SmtpEmailSenderTests` and `DeliveryWorkerSmtpTests` (scripted fake server), `TemplateRendererTests`, `EmailConfigurationTests` |
| M5 recipients and consumers | the three service-client test classes, the counterpart tests above, `EventHandlerValidationTests`, `NotificationKafkaTests` |
| M6 security email | `SecurityEmailEndpointTests`, `SecurityEmailIntakeTests`, Identity's delivery tests |
| M7 history and preferences | `NotificationHistoryApiTests`, `PreferenceApiTests`, `PublicApiRateLimitAndLogTests` |
| M8 Gateway and runbook | the Gateway route tests, `RunbookDocumentTests` |
| M9 end to end | `NotificationScenarioTests` (below), `NotificationKafkaOutageTests` |

### The end-to-end scenarios (M9)

`tests/EndToEnd/EnterpriseCommerce.Checkout.EndToEndTests/NotificationScenarioTests.cs` runs the **real** Order, Payment, Fulfillment and Notification hosts in one process, each on its own SQL Server database, exchanging events through the real broker. Notification consumes the real `order.events`, `payment.events` and `fulfillment.events`, calls the **real Order host** for the customer (in process, with a real `svc-notification` service token and Order's real policy), and sends through its real SMTP adapter. **Stubbed and faked, and labelled so in the code:** Identity's notification address and Tenant & Merchant's notification recipients are stubs at the HTTP level (`NotificationStubs`), and SMTP is the scripted `FakeSmtpServer`. Every assertion reads the persisted rows and the messages the fake received.

| Scenario | What it shows |
|---|---|
| N01 | A confirmed checkout sends exactly one customer `order-confirmed` email and one merchant email per Owner and Admin, none to Staff; each body names the order number and the total; the rows are the customer row, the fan-out parent and one child per recipient |
| N02 | A declined payment sends one `payment-declined` email and no confirmation, and no merchant email |
| N03 | An expired order (the payment window elapsed while the result was pending) sends one `order-expired` email |
| N04 | Dispatch sends `shipment-dispatched` and delivery sends `order-delivered`, with a tracking reference in the body and without one |
| N05 | A broker redelivery of the order's events, and then a replay of the whole topics from the beginning after the stopped consumers' offsets were reset, send nothing twice and stage no second row |
| N06 | A merchant who opted out of `MerchantOrderActivity` (through Notification's public API with a real merchant token) gets no merchant email, and the customer still gets one |
| N07 | An unverified customer address is `Suppressed` (`recipient-ineligible`) and no customer email is sent; the merchant's emails still go out |
| N08 | An SMTP outage (a scripted `421`) defers all three deliveries; after the recovery each is sent once |
| N09 | A refused connection (the provider's port closed), then a restarted host with the right settings: the durable rows are retried and delivered once |
| N10 | An ambiguous outcome after `DATA` twice ends in `RequiresIntervention` (`ambiguous-twice`) with exactly two sends reaching the provider and none after |
| N11 | A stopped Notification host loses no event and sends nothing twice when it starts; a restart while deliveries wait for a retry delivers each once |
| N12 | Two tenants' orders: each customer and merchant receives only their own order's email, and every row carries its own tenant |
| N13 | An inactive tenant sends no merchant email (`tenant-inactive`) while the customer's email is sent |

**What they do not prove.** The stubs prove nothing about the real Identity and Tenant & Merchant (their own endpoints are tested in their projects, above, and the real Identity-to-Notification path in `SecurityEmail.EndToEndTests` of M6, 7 passed now). The fake SMTP server proves the adapter's conversation and classification, not a provider's behavior. The 30-second retry backoff is real in these scenarios: a scenario that waits for a retry brings `NextAttemptAt` forward in SQL instead of waiting, which tests the retry and the recovery, not the backoff timing (that is unit-tested). **A connection refused is simulated by a closed port** and an ambiguous timeout by the fake dropping the connection after `DATA`, not by a provider timeout.

### The broker outage (M9)

`NotificationKafkaOutageTests` stops the broker container with the three consumers running and a second batch queued in the producer, checks that the host stays alive and ready (the broker is never part of readiness), starts the broker, and checks that the consumers recover on their own: every event of both batches has exactly one processed-event record, every order confirmation exactly its two rows, no idempotency key is repeated, and `/health/consumer` is healthy again. It runs alone, after the parallel tests, because it stops the shared broker.

## 14. Measurements

Opt-in (`EC_TEST_MEASURE=true`), never in CI: `tests/Notification/EnterpriseCommerce.Notification.IntegrationTests/Measurements/NotificationMeasurements.cs`, rows appended to `EC_TEST_MEASURE_OUTPUT`. **Local, single-machine numbers, one run each, nothing excluded.** The machine: the developer's Windows laptop, an Intel Core i5-10300H (4 cores, 8 threads), the Docker Desktop VM (WSL2) with 8 CPUs and **3.8 GiB** of memory in this run (the earlier phases recorded 7.7 GiB), no CPU limit on the test container; SQL Server 2022 CU27 and Kafka 4.4.0 (one broker, KRaft) in Compose on the same VM; the .NET 10.0.301 SDK container on the Compose network; the in-memory test server with real RS256 tokens. **The SMTP server is the scripted loopback fake, and Order, Tenant & Merchant and Identity are instant fakes**, so the figures are Notification's own cost (HTTP pipeline, token validation, encryption, the inbox, SQL transactions and locks, rendering, the SMTP conversation with a server at zero distance), not a provider's: a real provider adds its own latency, rate limits and failures, and none of this predicts production throughput. Each scenario starts from a cleaned throwaway database; the host's delivery worker polls every 100 ms where it runs, which bounds the end-to-end figures from below.

| Scenario | Concurrency | Operations | Elapsed | Throughput | p50 ms | p95 ms | p99 ms | Outcome classes |
|---|---|---|---|---|---|---|---|---|
| security email accepted, POST to 202 (token validation, validation, encryption, one transaction), sequential | 1 | 200 | 2.31 s | 86.4/s | 11.0 | 17.0 | 22.3 | 202: 200 |
| security email accepted, POST to 202, 16 concurrent callers | 16 | 400 | 3.28 s | 121.9/s | 133.5 | 163.6 | 176.0 | 202: 400 |
| claim of due notifications in batches of 20 (latency per claim call), 1 claimer, 2000 due rows | 1 | 2000 | 0.72 s | 2772.3/s | 6.2 | 9.0 | 20.7 | - |
| the same, 4 concurrent claimers | 4 | 2000 | 0.28 s | 7104.9/s | 9.8 | 17.6 | 27.3 | - |
| the same, 8 concurrent claimers | 8 | 2000 | 0.25 s | 8128.1/s | 15.6 | 33.3 | 62.1 | - |
| SMTP send to the scripted fake server (connect, EHLO, MAIL, RCPT, DATA, QUIT), adapter-reported duration, sequential | 1 | 200 | 0.25 s | 813.1/s | 1.0 | 1.4 | 2.1 | Accepted: 200 |
| the same, 8 concurrent senders | 8 | 200 | 0.07 s | 2972.4/s | 1.9 | 5.9 | 7.3 | Accepted: 200 |
| `OrderConfirmed` published to the customer's email accepted by the provider (consume, stage, claim, resolve, render, send), sequential | 1 | 40 | 10.90 s | 3.7/s | 138.4 | 165.2 | 172.0 | - |
| the same, until the merchant's two emails (fan-out parent and its two children) are also accepted | 1 | 40 | 10.89 s | 3.7/s | 269.7 | 304.0 | 308.5 | - |
| inbox consumer stages a backlog of `OrderConfirmed` (two rows each), 3 partitions (includes host start and group join) | 1 | 500 | 8.71 s | 57.4/s | - | - | - | - |
| `OrderConfirmed` applied through the inbox, first delivery (record and two notification rows) | 1 | 100 | 0.83 s | 119.9/s | 7.6 | 11.2 | 14.1 | - |
| the same `OrderConfirmed` delivered again (the processed-event record answers, nothing staged) | 1 | 100 | 0.32 s | 309.0/s | 2.9 | 4.4 | 5.9 | - |
| backlog recovery: 1000 deferred notifications sent after the provider recovered (batch 20, parallelism 4; one message each, asserted) | 4 | 1000 | 6.89 s | 145.1/s | - | - | - | - |

**Reading them:**

- Every accepted request answered `202` and every send was accepted: nothing is filtered, so a failure would show in the outcome classes. The claim scenario asserts that no row was claimed twice.
- The acceptance latency is dominated by the token validation and one encrypted insert; under 16 concurrent callers the p50 of 133.5 ms is queueing on this machine (the test server, the SQL Server and the callers share the same 8 CPUs), not a per-request cost.
- The claim scales from 2,772 to 8,128 rows per second with eight claimers (`READPAST` keeps them apart), far above the delivery rate that SMTP allows, so the claim is not the bottleneck. The p99 grows with the claimers because they contend for the same index pages.
- The end-to-end latency of 138 ms at p50 is the delivery worker's 100 ms poll plus the consumer, the staging transaction, the three resolutions (instant fakes here) and one send; the customer's email is accepted about 130 ms before the merchant's, because the merchant's path needs the fan-out claim first.
- A duplicate event costs one lookup, about a third of the first delivery at p50 (2.9 ms against 7.6 ms).
- **Backlog recovery:** 1,000 deferred notifications were sent in 6.89 s, 145 per second with a parallelism of 4 and a batch of 20, one message each. That rate is bounded by the worker's parallelism, its batch and the claim cycle against a fake that answers at once; a real provider's per-message latency and rate limits would lower it, which is why the parallelism and the batch are settings (section 2 of `NOTIFICATION_OPERATIONS.md`).
- **Bottlenecks:** the delivery worker's parallelism and poll interval bound the send rate before the claim does; the inbox consumer applies one fact per transaction per partition; every instance claims from the same table.

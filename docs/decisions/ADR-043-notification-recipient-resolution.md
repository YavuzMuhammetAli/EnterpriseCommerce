# ADR-043: Notification Recipient Resolution

- **Status:** Accepted (2026-12-11, by the project owner, with the Phase 10 plan)
- **Date:** 2026-12-11
- **Phase:** 10 (Notification)
- **Related:**
  - [ADR-014](ADR-014-logical-tenant-isolation.md): a tenant ID is not proof
  - [ADR-017](ADR-017-token-session-and-protocol-strategy.md): `svc-` service clients and local token validation
  - [ADR-021](ADR-021-merchant-invitations-and-membership-administration.md): Identity's email verification answers a verdict and never returns an address (section 2 and the rejected alternative)
  - [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md): section 4, what a message never carries
  - [ADR-025](ADR-025-merchant-authorization-through-tenant-merchant-membership-verification.md): Tenant & Merchant's internal membership verification
  - [ADR-038](ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md): the model for a cross-service internal endpoint
  - [ADR-040](ADR-040-notification-service-design.md): per-attempt resolution
  - [ADR-044](ADR-044-notification-event-subscriptions.md): the events that start a notification
- **Amends:** ADR-031 section 9 and ADR-038 section 1, in what they imply about Order's internal surface: Order gains a **second** internal endpoint, the notification context (section 1). ADR-031's status line points here. [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md) says "one internal endpoint exists" and is updated with the endpoint's implementation (Phase 10 M5).
- **Records, without amending:** a **change of posture** against ADR-021, which rejected "Identity returns the account's email for a subject" for Tenant & Merchant (section 2). ADR-021 and its endpoint are unchanged.
- **Design and evidence:** [PHASE_10_NOTIFICATION.md](../architecture/PHASE_10_NOTIFICATION.md).

## Context

- **No event carries a recipient.** `OrderConfirmed`, `PaymentFailed` and the fulfillment events carry no customer subject and no address. This is deliberate (ADR-023 section 4, ADR-038 section 2).
- **No endpoint returns an address by subject.** Identity's email verification returns a verdict only (ADR-021 section 2). Memberships at Tenant & Merchant store only a `SubjectId`, and no internal member listing exists.
- **Order's one internal endpoint is not reusable.** The fulfillment snapshot answers `Confirmed` orders only and is scoped to `svc-fulfillment` (ADR-038 section 1). A decline email concerns an order that never confirmed.
- **Resolution must be narrow.** Each missing fact needs the smallest authenticated answer that serves one purpose.

## Decision

Three new internal endpoints, each with its own audience, scope and **allow-list that is empty by default and accepts only `svc-` client IDs** (startup refuses another entry). The caller is `svc-notification` in every case. Each endpoint answers with `Cache-Control: no-store`, is never routed by the Gateway, and changes nothing. All three are backward compatible: **no domain change, no event change and no migration** in the callee.

### 1. Order: the notification context

`GET /internal/v1/orders/{orderId:guid}/notification-context`

| Part | Rule |
|---|---|
| Token | A service token, audience `order-api`, scope `svc.order.notification-context` |
| Allow-list | `Order:NotificationContexts:AllowedClientIds`, empty by default |
| `200` | `orderId`, `tenantId`, `orderNumber`, `customerSubject`, `status`, `currency`, `total`, `lineCount` |
| `404 order-not-found` | No such order |
| Status | The order is answered **in any status** |

- **What it omits on purpose:** the lines, every price per line, the payment, the reservation and the idempotency data. A notification needs none of them.
- **What it carries that no event may:** `customerSubject`. It crosses one authenticated, allow-listed, HTTPS call, and Notification does not store it beyond `RecipientSubject` on the notification (needed for the history and the preference check). It is never logged and never put in a message.
- **Notification cross-checks `tenantId`** against the event's `tenantId`. A mismatch is a contract violation: the notification goes to `RequiresIntervention` with the code `recipient-contract-violation` and nothing is sent.
- The read side is a query on Order's read model. The order's status at the time of the call does not matter for a notification about an earlier fact.

### 2. Identity: the notification address

`GET /internal/v1/accounts/{accountId:guid}/notification-address`

| Part | Rule |
|---|---|
| Token | A service token, audience `identity-api`, scope `svc.identity.notification-recipients` |
| Allow-list | `Identity:NotificationRecipients:AllowedClientIds`, empty by default |
| `200` | `{ "result": "Deliverable" \| "Unverified" \| "Inactive", "email": "..." }`. **`email` is present only for `Deliverable`.** |
| `404` | Unknown account (the caller is a trusted service, so this is no enumeration risk, as in ADR-021) |

- **Decision order:** unknown account is `404`; an account that is not `Active` is `Inactive`; an unconfirmed email is `Unverified`; otherwise `Deliverable` with the address.
- **A narrow exception to "verdict, never address".** ADR-021 section 2 chose a verdict because Tenant & Merchant already held the address and needed only a comparison, and it rejected returning the address because Tenant & Merchant "does not need" it. **Notification does need it:** it cannot send an email without the address, and it holds none. The exception is limited in four ways:
  - **only the allow-listed `svc-notification`** can call it, under a scope that grants nothing else
  - **the address is returned only when the account is `Active` and its email is confirmed**
  - the answer is `no-store`, and **the address is never logged**, by Identity or by Notification
  - Notification **never stores it** (section 5)
- Identity's own verdict endpoint (ADR-021) is unchanged and keeps its rule.
- **Ineligible accounts** (`Unverified`, `Inactive`) make the notification `Suppressed/recipient-ineligible`.

### 3. Tenant & Merchant: the notification recipients

`GET /internal/v1/tenants/{tenantId:guid}/notification-recipients`

| Part | Rule |
|---|---|
| Token | A service token, audience `tenant-merchant-api`, scope `svc.tenant-merchant.notification-recipients` |
| Allow-list | `TenantMerchant:NotificationRecipients:AllowedClientIds`, empty by default |
| `200` | `{ "tenantId": "...", "recipients": [ { "subjectId": "...", "role": "MerchantOwner" \| "MerchantAdmin" } ] }` |
| `404 tenant-not-found` | No such tenant, **or the tenant is not active** |

- **Only active members with the role Owner or Admin of an active tenant.** `MerchantStaff` is excluded. An inactive tenant answers `404`, so a closed tenant receives nothing.
- No name, no address and no other member data is returned. The answer is not paged: only Owners and Admins are listed, a small set.
- Unlike the verdict endpoint of ADR-025, this one lists members. It is a different question (who should be told) and it never answers whether a given subject is a member.

### 4. How resolution is used (per attempt)

- **At every delivery attempt**, the worker resolves what it needs, uses it in memory, and discards it (ADR-040 section 4).
  - A customer notification: Order's context for `customerSubject`, then Identity's address for that subject.
  - The merchant fan-out: Tenant & Merchant's recipients for the event's `tenantId`, then one child per subject. Each child resolves its own address at its own attempt.
- **A resolution outage** (unreachable, `5xx`, a timeout, no service token, `401`, `403`) is transient: the notification is retried and consumes no send attempt (ADR-040 section 5).
- **A contract violation** (a tenant mismatch, an unreadable answer, a `Deliverable` without an address) is `RequiresIntervention`.
- **The only subject stored** is `RecipientSubject` on the notification, for the history and the preference check. **No address is stored, ever,** outside the transient security-email content of ADR-042.

### 5. Why per attempt, and never stored

- An account that is disabled, or whose email changes (no flow exists today), is honoured at the next attempt.
- The database holds no mailing list. A leak of Notification's database exposes subjects and order numbers, not addresses.
- The cost is one more synchronous call per attempt, and a dependency on Identity at delivery time, which retry and maximum age bound.

### 6. Changes outside Notification

- **Order** gains the endpoint, a query, its audience-scope-allow-list settings and tests. **Identity** gains the endpoint, its policy and tests. **Tenant & Merchant** gains the endpoint, its policy and tests.
- **`deploy/dev/bff-dev-keys.cs`** registers `svc-notification` at Identity with the scopes `svc.identity.notification-recipients`, `svc.order.notification-context` and `svc.tenant-merchant.notification-recipients`, and generates the three allow-list entries and Notification's client settings. They are never committed.
- **IDENTITY_API_CONTRACT, ORDER_API_CONTRACT and TENANT_MERCHANT_API_CONTRACT** are updated as each endpoint is implemented (Phase 10 M5, M6 and M10).

## Consequences

- **Positive:**
  - No subject or address enters Kafka. Notification keeps no address.
  - Each endpoint is the smallest answer for one purpose, behind its own scope and an empty-by-default allow-list.
  - A disabled or unverified account never receives mail, and a closed tenant never receives merchant mail.
- **Negative:**
  - Identity discloses an address to a second service, which is a real widening of personal-data flow that is limited, not removed.
  - Order, Identity and Tenant & Merchant each gain an internal surface and an allow-list to operate.
  - Three synchronous dependencies at delivery time.

## Alternatives considered

- **Carry the subject and the address in the events:** forbidden by ADR-023 section 4. Rejected.
- **Store the address on the notification when staged:** it ages, ignores disablement, and makes the database a mailing list. Rejected.
- **Reuse the fulfillment snapshot:** it is `Confirmed` only and scoped to `svc-fulfillment`. A decline email would never resolve. Rejected.
- **Identity's verdict endpoint plus an address supplied by Order:** Order holds no address. Rejected.
- **A replicated address projection in Notification fed by Identity events:** Identity publishes no events, and a projection of addresses is a mailing list. Rejected.
- **Notification calls Identity with the user's token (acting for the user):** token exchange is out of scope (PHASE_2_2 section 5.7), and a background worker has no user token. Rejected.
- **Tenant & Merchant returns every member with the role:** `MerchantStaff` is not a notification audience, and a full listing exceeds the need. Rejected.

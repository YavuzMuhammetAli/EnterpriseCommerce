# Notification API Contract

The HTTP API of the Notification service. The cross-service conventions (problem details, `X-Correlation-ID`, paging, `ETag` and `If-Match`, the body limit) are in [README.md](README.md).

- **Status:** **implemented in Phase 10** (designed 2026-12-11, implemented 2026-12-12, tested locally, not CI-verified): the security-email endpoint (M6) and the history and preferences endpoints (M7). This document is the contract the implementation is built and tested against. Operations: [NOTIFICATION_OPERATIONS.md](../operations/NOTIFICATION_OPERATIONS.md).
- **Decisions:**
  - [ADR-040](../decisions/ADR-040-notification-service-design.md): the design
  - [ADR-041](../decisions/ADR-041-email-provider-port-mailkit-smtp-adapter-and-development-sink.md): the email provider
  - [ADR-042](../decisions/ADR-042-security-email-intake-and-encrypted-transient-content.md): the security-email endpoint
  - [ADR-043](../decisions/ADR-043-notification-recipient-resolution.md): how recipients are resolved
  - [ADR-044](../decisions/ADR-044-notification-event-subscriptions.md): the events that start a notification
- **Design:** [PHASE_10_NOTIFICATION.md](../architecture/PHASE_10_NOTIFICATION.md).
- **Caller of the internal endpoint:** Identity, as defined in [IDENTITY_API_CONTRACT.md section 4a](IDENTITY_API_CONTRACT.md#4a-outbound-security-email-handover-to-notification-internal).
- **Dependencies at delivery time** (never at request time): Order's notification context, Identity's notification address and Tenant & Merchant's notification recipients (ADR-043).

## 1. Summary

| Endpoint | Caller | Section |
|---|---|---|
| `GET /api/v1/notifications` | Storefront customer | [3](#3-the-customers-history) |
| `GET /api/v1/notifications/{id}` | Storefront customer | [3](#3-the-customers-history) |
| `GET /api/v1/notifications/preferences` | Storefront customer or merchant user | [4](#4-preferences) |
| `PUT /api/v1/notifications/preferences/{category}` | Storefront customer or merchant user | [4](#4-preferences) |
| `POST /internal/v1/security-emails` | `svc-identity` (service) | [6](#6-the-security-email-endpoint-internal) |
| `GET /health`, `/health/live`, `/health/ready`, `/health/delivery`, `/health/consumer` | Anonymous | `NOTIFICATION_OPERATIONS.md` (written in Phase 10 M8) |

**Rules for every endpoint:**

- **No endpoint creates a notification for a caller.** Notifications come from events and from the security-email endpoint only. A customer cannot send, resend or delete one.
- **The subject comes from the token only.** No route, query or body names a customer.
- **No address, link or body is ever returned.** The history shows what was sent about, never to which address, and never the text.
- **Request bodies** are JSON of at most 64 KiB (`413` above it), except the security-email endpoint (8 KiB). A member that the contract does not define answers `400`, and so does malformed JSON.
- **Responses** carry `Cache-Control: no-store`: every answer under `/api` and `/internal`, a problem, a `401` and a `403` included.
- **`X-Correlation-ID`** is optional: 1 to 64 of `A-Z a-z 0-9 - _ . :`, and otherwise a new one is generated. It is echoed on the response, added to every problem, and stored on every notification it creates.
- **Errors** are RFC 9457 problem details with `type` `https://errors.enterprisecommerce.example/notification/<code>` (section 8). They never carry exception, SQL, provider or dependency details.

## 2. Authorization

### 2.1 Tokens

Notification has **three authentication schemes**, each with a single audience and bound to its own route group's policy. The fallback policy denies any endpoint without a policy. That is why a wrong-audience token answers `401` and not `403`.

| Route group | Scheme and audience (setting) | Also required |
|---|---|---|
| History: `/api/v1/notifications` and `/api/v1/notifications/{id}` | `customer`, `ec-storefront` (`Notification:Authentication:CustomerAudiences`) | `ec_ptype=user`, a non-empty `sub`, a client that is not a `svc-` client |
| Preferences, storefront | `customer`, `ec-storefront` | the same |
| Preferences, merchant | `merchant`, `ec-merchant` (`Notification:Authentication:MerchantAudiences`) | the same |
| Internal: `/internal/v1/security-emails` | `service`, `notification-api` (`Notification:Authentication:ServiceAudience`) | `ec_ptype=service`, scope `svc.notification.security-email`, a client in `Notification:SecurityEmails:AllowedClientIds` |

- **The preferences routes accept either user audience,** each through its own scheme, and both name the same subject. A merchant token is not accepted by the history routes. Both audiences see and change the same state: all three categories are listed whichever token reads them (a subject that is both a customer and a merchant member has one preference state).
- **`401`:** no token, another audience, another issuer, an unknown signing key, an expired token, or a token that is not `at+jwt`.
- **`403`:** a token of the route's own audience that is not allowed: a service token on a user route, a user token on the internal route, a missing scope, or a client outside the allow-list.
- **Ignored:** tenant, role or customer claims a token might carry. The Gateway does not authorize.
- The allow-list is **empty by default, which denies every caller**, and startup refuses an entry that is not a `svc-` client.

### 2.2 Rate limiting

- **The public routes** (history and preferences) have a **fixed-window limiter per subject.** A request over the limit answers `429` with `Retry-After` (seconds) and a problem of type `rate-limited`. The window and the limit are configuration (`Notification:RateLimiting:PermitLimit`, default **60**, 1 to 10000, and `Notification:RateLimiting:WindowSeconds`, default **60**, 1 to 3600; an invalid value stops the startup).
- **One allowance per subject** is shared by the history and the preferences routes, and by both user schemes of that subject. The limiter runs after authentication, so a request without a valid token is refused (`401`, `403`) and never uses a subject's allowance. `Retry-After` is the whole seconds until the window ends (at least 1).
- **The internal endpoint is not rate limited by subject.** Its caller is one trusted service and its retries are bounded by Identity.
- The limit is per service instance, not shared. Notification has no distributed counter (a production gate, [PHASE_10_NOTIFICATION.md](../architecture/PHASE_10_NOTIFICATION.md#11-production-readiness-gates)).

## 3. The customer's history

### 3.1 List

`GET /api/v1/notifications?page=&pageSize=`

- **The caller's own notifications, newest first** (by creation time, then ID).
- **Paging:** offset paging. `page` starts at 1, `pageSize` is 20 by default and at most 100. An out-of-range or non-integer value answers `400`.
- **The answer** is `{ "items": [...], "page": 1, "pageSize": 20, "totalCount": 42 }`. An item:

```json
{
  "id": "0193d0a0-0000-7000-8000-000000000001",
  "kind": "shipment-dispatched",
  "status": "Sent",
  "reference": "EC-0000000042",
  "createdAt": "2026-12-11T10:00:05+00:00",
  "sentAt": "2026-12-11T10:00:09+00:00"
}
```

- **`kind`** is an open set: the template key (`order-confirmed`, `order-expired`, `payment-declined`, `shipment-dispatched`, `order-delivered`, `fulfillment-cancelled`, and `merchant-order-received` when the subject is also a merchant member: the history is by subject, and a storefront token of that subject reads it). A client treats an unknown value as a generic notification.
- **`status`** is an open set: `Pending`, `Processing`, `RetryScheduled`, `Sent`, `Failed`, `Suppressed`, `RequiresIntervention`. **`Sent` means the email provider accepted the message. It does not mean delivered or read.** A client treats an unknown value as not final.
- **`reference`** is the order number, or `null`.
- **`sentAt`** is `null` until the message was accepted.
- **Security emails are not listed.** They have no subject (ADR-042), and their content is a credential.

### 3.2 Read

`GET /api/v1/notifications/{id}` answers `200` with the same representation, or `404 notification-not-found` for an unknown notification **or another subject's.** The two are indistinguishable.

## 4. Preferences

The categories are `Security`, `OrderUpdates` and `MerchantOrderActivity` (ADR-040 section 8).

### 4.1 Read

`GET /api/v1/notifications/preferences` answers `200` with an `ETag: "<tag>"`:

```json
{
  "categories": [
    { "category": "Security", "mandatory": true, "enabled": true },
    { "category": "OrderUpdates", "mandatory": true, "enabled": true },
    { "category": "MerchantOrderActivity", "mandatory": false, "enabled": true }
  ]
}
```

- **A mandatory category is always `enabled: true`.**
- **`MerchantOrderActivity` is `enabled: true` when the subject has never changed it** (on by default).
- **The tag** covers the subject's whole preference state. It changes when any category changes. A subject with no stored preference has the stable tag `"0"`; the tag is the quoted version, which starts at 0 and grows by 1 with every real change.
- `category` is an open set. A client ignores a category it does not know.

### 4.2 Change

`PUT /api/v1/notifications/preferences/{category}` with

```json
{ "enabled": false }
```

- **`If-Match: "<tag>"` is required** (`428` without it; `412` for a malformed, weak or wildcard tag, or a tag that is not current).
- **`409 category-mandatory`:** the category is mandatory. **Any `PUT` to a mandatory category answers `409`,** whatever the value.
- **`404 category-not-found`:** the route names no known category.
- **`200`** with the full representation of section 4.1 and the new `ETag`. A change to the value that already holds is a no-op: `200`, no audit row and an unchanged tag.
- **Every change is audited** (subject, category, old and new value, time, correlation ID) in an append-only table that no endpoint exposes.
- **The change applies to notifications already staged:** the preference is checked at delivery time (ADR-040 section 8).
- **The order of checks:** the token, then the body and route shape (`400`, `404`), the mandatory rule (`409`), the `If-Match` header (`428`), then under the row lock the tag (`412`).

## 5. What the API never does

- It never returns an address, a link, a rendered body or a provider message ID.
- It never exposes another subject's notification, or a count of them.
- It never lets a merchant read a customer's notifications.

## 6. The security-email endpoint (internal)

`POST /internal/v1/security-emails` implements [IDENTITY_API_CONTRACT.md section 4a](IDENTITY_API_CONTRACT.md#4a-outbound-security-email-handover-to-notification-internal) and [ADR-042](../decisions/ADR-042-security-email-intake-and-encrypted-transient-content.md).

**Authorization:** a service token, audience `notification-api`, scope `svc.notification.security-email`, a client in `Notification:SecurityEmails:AllowedClientIds`. The Gateway never routes it.

**Headers:** `Authorization: Bearer <token>`, `Content-Type: application/json`, and `Idempotency-Key`, which is **required and must equal `deliveryId`**.

**Request body** (at most 8 KiB):

```json
{
  "deliveryId": "0193d1a0-0000-7000-8000-000000000001",
  "purpose": "EmailConfirmation",
  "recipient": "user@example.test",
  "link": "https://accounts.example.test/account/confirm-email?token=...",
  "expiresAtUtc": "2026-12-12T10:00:00+00:00"
}
```

| Member | Rule |
|---|---|
| `deliveryId` | Required. A GUID. |
| `purpose` | Required. `EmailConfirmation` or `PasswordReset`. |
| `recipient` | Required. A valid email address of at most 254 characters. |
| `link` | Required. An absolute `https` URL whose origin is in `Notification:SecurityEmails:AllowedLinkOrigins` and whose path is the purpose's landing path. |
| `expiresAtUtc` | **Optional.** A timestamp in the future: the token's expiry. It bounds how long Notification tries (ADR-040 section 5). A value in the past is `400`. This member is an addition to section 4a. |

**Answers:**

| Status | Meaning |
|---|---|
| `202` | Accepted. Body `{ "notificationId": "...", "status": "Pending" }`. The email is sent asynchronously. |
| `200` | The key was seen with the **same content**. The same body, with the current `status`. Nothing changes. |
| `400 validation-failed` | A member is invalid, the key is missing or differs from `deliveryId`, or the body has an unknown member. `errors` names the member and never echoes the value. |
| `401`, `403` | No valid token for Notification, or a token that is not an allowed caller (section 2.1) |
| `413` | The body is over 8 KiB |
| `422 idempotency-key-reuse` | The key was seen with **different content.** Permanent for Identity. **Never `409`: Identity reads `409` as accepted.** |
| `503` | The database is unavailable. Comes with `Retry-After`. Transient for Identity. |

- **Identity's reading** (section 4a): `2xx` is accepted. `401`, `408`, `429` and `5xx` are retried. Other `4xx` are permanent.
- **`202` means accepted for delivery, not delivered.**
- **Nothing is logged** of the recipient, the link or the body. The recipient and link are stored encrypted, transiently, and deleted at the terminal state or at expiry (ADR-042 section 4).

## 7. Idempotency

| Endpoint | Rule |
|---|---|
| Security emails | `Idempotency-Key` = `deliveryId`. The notification key is `security:{clientId}:{deliveryId}`. A repeat with the same content answers `200`. A different content answers `422`. |
| Preferences | No key. A change is idempotent by its target value, and `If-Match` makes a retry safe. |
| History | Reads. |

## 8. Problems

| Status | Code | Meaning |
|---|---|---|
| `400` | `validation-failed` | A member, a query value or a path value is invalid; `errors` names it |
| `400` | (RFC 9110 `#section-15.5.1`) | The body is malformed, has an unknown member, or a value of the wrong type |
| `401` | (empty body) | No valid token for the route's audience (section 2.1) |
| `403` | (empty body) | A token of the route's audience that is not allowed on the route |
| `404` | `notification-not-found` | No such notification of the caller |
| `404` | `category-not-found` | An unknown preference category |
| `409` | `category-mandatory` | The category cannot be changed |
| `412` | `precondition-failed` | The `If-Match` tag is malformed, weak, a wildcard, or not current |
| `413` | (RFC 9110 `#section-15.5.14`) | The body is over its limit |
| `422` | `idempotency-key-reuse` | The security-email key was used with other content |
| `428` | `precondition-required` | A preference change without `If-Match` |
| `429` | `rate-limited` | Too many requests. Comes with `Retry-After`. |
| `503` | (RFC 9110 `#section-15.6.4`) | The Notification database is unavailable. Comes with `Retry-After`. |

Every problem has `type`, `title`, `status`, `instance` (`"<METHOD> <path>"`), `traceId` and `correlationId`.

## 9. Gateway

- **Development:** the Gateway routes `/api/v1/notifications/**` on `localhost:7000` to the service (port 7109; the service's own HTTP port is 5109).
- **Internal paths are never routed:** every `/internal/**` path answers `404` at the Gateway, including `/internal/v1/security-emails`.
- **No BFF page calls this API yet.**

## 10. Not provided

- **Any channel except email:** no SMS, no push, no in-app notification center.
- **A delivered, opened or bounced status:** the provider's acceptance is the last fact known (production gate).
- **A merchant's own notification history:** merchants can set their preference only. The `ec-merchant` audience is not accepted by the history routes.
- **Disabling `Security` or `OrderUpdates`,** and any per-notification opt-out.
- **A per-recipient language:** no source of a locale exists. The default culture applies.
- **Invitation emails** (Tenant & Merchant's handoff), password-changed and new-device notices, and refund emails (no refund events exist).
- **Resend or delete by the customer.** An operator requeues a notification ([NOTIFICATION_OPERATIONS.md](../operations/NOTIFICATION_OPERATIONS.md)).
- **An administrative view** across subjects or tenants.

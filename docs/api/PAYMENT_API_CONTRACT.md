# Payment API Contract

The HTTP API of the Payment service. The cross-service conventions (problem details, `X-Correlation-ID`, `Idempotency-Key`, the body limit) are in [README.md](README.md).

- **Decisions:**
  - [ADR-034](../decisions/ADR-034-payment-service-design.md): the design
  - [ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md): the checkout flow
  - [ADR-036](../decisions/ADR-036-payment-events-and-multiple-inbox-consumers.md): the events
- **Events:** [PAYMENT_EVENTS.md](../events/PAYMENT_EVENTS.md). **Operations:** [PAYMENT_OPERATIONS.md](../operations/PAYMENT_OPERATIONS.md).
- **Its caller:** Order's checkout saga ([ORDER_API_CONTRACT.md section 6a](ORDER_API_CONTRACT.md#6a-pay-for-an-order)).

## 1. Summary

| Endpoint | Caller | Section |
|---|---|---|
| `POST /internal/v1/payments` | Allow-listed service client (scope `svc.payment.payments`) | [3](#3-internal-create-a-payment) |
| `GET /api/v1/payments/{paymentId}` | Storefront customer | [4](#4-read-a-payment) |
| `GET /health`, `/health/live`, `/health/ready`, `/health/outbox`, `/health/consumer`, `/health/payments` | Anonymous | [PAYMENT_OPERATIONS.md section 3](../operations/PAYMENT_OPERATIONS.md#3-health) |

**Rules for every endpoint:**

- **Payments are simulated.** No endpoint accepts or returns card numbers, CVVs, cardholder credentials or provider secrets. A payment method is a synthetic token (ADR-034 section 4).
- **Request bodies** are JSON of at most 64 KiB (`413` above it). A member that the contract does not define answers `400`, and so does malformed JSON.
- **Responses** carry `Cache-Control: no-store`. A payment representation carries `ETag: "<version>"`.
- **`X-Correlation-ID`** is optional: 1 to 64 of `A-Z a-z 0-9 - _ . :`, and otherwise a new one is generated. It is echoed on the response, added to every problem, and carried in Payment's events.
- **Errors** are RFC 9457 problem details with `type` `https://errors.enterprisecommerce.example/payment/<code>` (section 5). They never carry exception, SQL or provider details.
- **The Gateway routes `/api/v1/payments/**` only.** `/internal/**` is never routed.

## 2. Authorization

- **The internal endpoint** needs a service token:
  - audience `payment-api` (`Payment:Authentication:ServiceAudience`)
  - scope `svc.payment.payments`
  - a client in `Payment:Payments:AllowedClientIds`, which is **empty by default**. Deployment configuration adds `svc-order`.

  A payment is visible only to the client that created it.
- **The customer endpoint** needs a storefront user token, the Cart and Order rule:
  - audience `ec-storefront` (`Payment:Authentication:UserAudiences`)
  - `ec_ptype=user`, a non-empty `sub`, and a client that is not a `svc-` client
- **`401`:** no token, another audience or issuer, an unknown key, an expired token, or a token that is not `at+jwt`.
- **`403`:** a token of an accepted audience for the wrong endpoint. That covers a user token on the internal endpoint, a service token on the customer endpoint, and a service client missing from the allow-list or its scope.

## 3. Internal: create a payment

`POST /internal/v1/payments` with an **`Idempotency-Key`** (required: 1 to 100 of `A-Z a-z 0-9 . _ : -`; Order sends `order-{orderId}`) and:

```json
{
  "orderId": "0193c0a0-0000-7000-8000-000000000001",
  "tenantId": "0193b6a0-11aa-7bbb-8ccc-0d0e0f101112",
  "orderNumber": "EC-0000000042",
  "customerSubject": "0193b6a1-aaaa-7bbb-8ccc-0d0e0f101113",
  "amount": { "amount": 59.97, "currency": "EUR" },
  "payBy": "2026-11-29T10:13:00Z",
  "paymentMethod": "sim-approve"
}
```

**Validation** (`400 validation-failed`, `errors` names each member):

- `orderId` and `tenantId` are non-empty UUIDs. `orderNumber` is `EC-` and 10 digits.
- `customerSubject` is 1 to 200 characters, with no control characters and no surrounding whitespace.
- `amount.amount` is greater than 0, at most 4,950,000,000,000, with at most 2 decimals. `amount.currency` is `EUR`, `USD`, `GBP` or `TRY`.
- `payBy` is a timestamp with an offset.
- `paymentMethod` is 1 to 64 of `a-z 0-9 -`. It is an opaque synthetic token, never card data.

**What happens** (ADR-034 sections 5 to 7):

1. One transaction records the payment as `Initiated`, its charge operation (key `charge-{paymentId}`), and its first transition.
2. The first charge attempt runs inline. The answer reports the payment **in its state after that attempt**.
3. The worker continues: polling, reconciliation, and refunds after an order closure.

**Answers**, each with the payment (section 4's shape, without `history`):

| Status | When |
|---|---|
| `201` | Created. `Location: /api/v1/payments/{id}`. |
| `200` | A repeat with the same key and body: the payment in its current state. A repeat never charges twice. |

| Status | Code | When |
|---|---|---|
| `400` | `validation-failed` | A missing or malformed key, or an invalid member |
| `409` | `payment-exists` | Another key already created the order's payment. The problem has `paymentId`. |
| `409` | `order-closed` | Payment has recorded the order's closure (`OrderCancelled` or `OrderExpired`). Nothing is stored. |
| `409` | `payment-window-elapsed` | `payBy` is not in the future on Payment's database clock. Nothing is stored. |
| `422` | `idempotency-key-reused` | The key was used with another body |
| `503` | (RFC 9110 `#section-15.6.4`) | The Payment database is unavailable. Comes with `Retry-After: 5`. |

**Idempotency:**

- **Scope:** the key is scoped to the calling client.
- **Fingerprint:** every body member.
- **Retention:** the payment's lifetime.
- **Concurrent duplicates** create one payment. The later request answers `200` with it.
- **A lost answer:** repeat the identical request with the same key.

## 4. Read a payment

`GET /api/v1/payments/{paymentId}` answers `200` with `ETag: "<version>"`, or `404 payment-not-found` for an unknown payment or another customer's.

```json
{
  "id": "0193c0b0-0000-7000-8000-000000000009",
  "orderId": "0193c0a0-0000-7000-8000-000000000001",
  "orderNumber": "EC-0000000042",
  "version": 3,
  "status": "Succeeded",
  "failureReason": null,
  "amount": { "amount": 59.97, "currency": "EUR" },
  "refund": null,
  "createdAt": "2026-11-29T10:00:01+00:00",
  "updatedAt": "2026-11-29T10:00:01+00:00",
  "history": [
    { "version": 1, "status": "Processing", "reason": null, "at": "2026-11-29T10:00:01+00:00" },
    { "version": 2, "status": "Succeeded", "reason": null, "at": "2026-11-29T10:00:01+00:00" }
  ]
}
```

- **`status`** is the public status, an **open set**. A client treats an unknown value as not final.

  | Public | Internal statuses (ADR-034 section 5) |
  |---|---|
  | `Processing` | `Initiated`, `Processing`, `Unresolved`, and `RequiresIntervention` before a success |
  | `Succeeded` | `Succeeded` |
  | `Failed` | `Failed` |
  | `RefundPending` | `RefundPending`, and `RequiresIntervention` after a success |
  | `Refunded` | `Refunded` |

- **`failureReason`** (`Failed` only) is an open set: `Declined`, `PaymentWindowElapsed`, `OrderClosed`.
- **`refund`** is `null`, or `{ "status": "Pending" | "Refunded", "requestedAt": "..." }` once a refund was required. It reports `Pending` until the provider has confirmed the refund.
- **`history`** lists the public status changes, oldest first. Internal reasons, intervention details, provider references and operations are never shown.
- **The `ETag`** changes with every internal transition.

## 5. Problems

| Status | Code |
|---|---|
| `400` | `validation-failed` |
| `401`, `403` | (no body beyond the standard problem) |
| `404` | `payment-not-found` |
| `409` | `payment-exists`, `order-closed`, `payment-window-elapsed` |
| `413` | (the body limit) |
| `422` | `idempotency-key-reused` |
| `503` | `Retry-After: 5`; the database is unavailable |

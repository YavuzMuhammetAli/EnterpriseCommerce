# Order API Contract

The HTTP API of the Order service. The cross-service conventions (problem details, `X-Correlation-ID`, `Idempotency-Key`, paging, `ETag`, the body limit) are in [README.md](README.md).

- **Decisions:**
  - [ADR-031](../decisions/ADR-031-order-service-and-checkout-saga.md): the design and the checkout saga
  - [ADR-032](../decisions/ADR-032-cart-checkout-hand-off-to-order.md): the cart hand-off
  - [ADR-033](../decisions/ADR-033-order-integration-events-and-the-inbox-consumer.md): events and the inbox
  - [ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md): payment and confirmation (Phase 8)
- **Events:** [ORDER_EVENTS.md](../events/ORDER_EVENTS.md). **Operations:** [ORDER_OPERATIONS.md](../operations/ORDER_OPERATIONS.md).
- **Dependencies:**
  - Cart's internal checkout hand-off ([CART_API_CONTRACT.md section 11](CART_API_CONTRACT.md#11-internal-checkout-hand-off-for-order))
  - Catalog's public product read ([CATALOG_API_CONTRACT.md section 2.2](CATALOG_API_CONTRACT.md#22-read-a-published-product))
  - Inventory's internal reservations ([INVENTORY_API_CONTRACT.md section 7](INVENTORY_API_CONTRACT.md#7-internal-reservations)), including the commit (Phase 8)
  - Payment's internal payment creation ([PAYMENT_API_CONTRACT.md section 3](PAYMENT_API_CONTRACT.md#3-internal-create-a-payment)), since Phase 8

## 1. Summary

| Endpoint | Caller | Section |
|---|---|---|
| `POST /api/v1/orders` | Storefront customer | [3](#3-check-out-the-cart) |
| `GET /api/v1/orders` | Storefront customer | [4](#4-list-the-callers-orders) |
| `GET /api/v1/orders/{orderId}` | Storefront customer | [5](#5-read-an-order) |
| `POST /api/v1/orders/{orderId}/payment` | Storefront customer | [6a](#6a-pay-for-an-order) |
| `POST /api/v1/orders/{orderId}/cancel` | Storefront customer | [6](#6-cancel-an-order) |
| `GET /internal/v1/orders/{orderId}/fulfillment-snapshot` | Service client `svc-fulfillment` (allow-listed) | [8](#8-gateway) |
| `GET /internal/v1/orders/{orderId}/notification-context` | Service client `svc-notification` (allow-listed) | [8](#8-gateway) |
| `GET /health`, `/health/live`, `/health/ready`, `/health/outbox`, `/health/consumer`, `/health/checkout` | Anonymous | [ORDER_OPERATIONS.md section 3](../operations/ORDER_OPERATIONS.md#3-health) |

**Rules for every endpoint:**

- **An order is always the caller's own.** Its owner is the token's `sub`, fixed at checkout. No route, query or body names a customer.
- **Another customer's order answers `404`,** like an unknown order.
- **The client never supplies** a price, a total, a currency, a merchant, a reservation, a payment result or a status. Order takes them from Cart, Catalog, Inventory and Payment. A customer never confirms an order.
- **Request bodies** are JSON of at most 256 KiB (`413` above it).
  - A member that the contract does not define answers `400`, and so does malformed JSON.
  - Numbers are whole numbers where the contract says so.
- **Responses** carry `Cache-Control: no-store`. An order representation carries `ETag: "<version>"`.
- **`X-Correlation-ID`** is optional: 1 to 64 of `A-Z a-z 0-9 - _ . :`, and otherwise a new one is generated.
  - It is echoed on the response and added to every problem.
  - It is propagated to Cart, Catalog and Inventory, and carried in Order's events.
- **Errors** are RFC 9457 problem details with `type` `https://errors.enterprisecommerce.example/order/<code>` (section 7). They never carry exception, SQL or dependency details.
- **Two internal endpoints exist:** the fulfillment snapshot for Fulfillment (section 8, [ADR-038](../decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md)) and, since Phase 10, the notification context for Notification (section 8, [ADR-043](../decisions/ADR-043-notification-recipient-resolution.md)). Nothing about the checkout saga or the Inventory reservation is exposed.

## 2. Authorization

Every customer endpoint needs a **storefront user token**, the same rule as Cart's (the internal endpoint of section 8 has its own rule):

- audience `ec-storefront` (`Order:Authentication:UserAudiences`)
- `ec_ptype=user`
- a non-empty `sub`
- a client that is not a `svc-` client

What is refused:

- **`401`:** no token, another audience (a merchant-portal `ec-merchant` token, or a service token of another service), another issuer, an unknown signing key, an expired token, or a token that is not `at+jwt`.
- **`403`:** a token of an allowed audience that is not a customer's user token. This includes a service token of Order's own audience `order-api`, which only the internal endpoints accept.
- **Ignored:** tenant, role or customer claims a token might carry. The Gateway does not authorize; Order does, on every request.

## 3. Check out the cart

`POST /api/v1/orders` with an **`Idempotency-Key`** header (required: 1 to 100 of `A-Z a-z 0-9 . _ : -`) and:

```json
{ "cartVersion": 4 }
```

`cartVersion` is the cart version the customer reviewed: the `ETag` or `version` of `GET /api/v1/cart`. It is a required whole number of at least 1.

**What happens** (ADR-031 section 3):

1. **The cart is read** at exactly that version, through Cart's internal checkout snapshot.
2. **Every product is revalidated** against Catalog's current published data: the variant is active, the merchant matches, and the price and currency are unchanged.
3. **The order is recorded** as `Pending`, with immutable line snapshots and totals computed by Order. The cart is cleared if it is still at that version.
4. **Inventory reserves the stock** of every line, all or nothing, until the payment window ends (15 minutes by default).

**Answers for an accepted checkout,** each with `Location: /api/v1/orders/{orderId}` and the order (section 5):

| Status | When |
|---|---|
| `201` | The order was created and its reservation finished in time. The status is `AwaitingPayment`, or `CheckoutFailed` with a `failureReason` (for example `InsufficientStock`). |
| `202` | The order was created and is still `Pending`. Inventory did not answer in time, and reservation continues in the background. Read the order again until it leaves `Pending`; it does so within about 2 minutes. |
| `200` | **A repeat** with the same key and body: the original order, in its current state. A repeat never creates a second order or a second reservation. |

**Refused before any order exists.** Nothing is stored, and the same key can be used again after the cause is fixed:

| Status | Code | When |
|---|---|---|
| `400` | `validation-failed` | A missing or malformed `Idempotency-Key`, or an invalid `cartVersion` (`errors` names it) |
| `409` | `cart-version-mismatch` | The cart is no longer at `cartVersion`. The problem has `currentVersion`. Read the cart, review it, and submit its version. |
| `409` | `cart-has-unavailable-items` | Cart marks a line as not available. The problem has `itemIds`. Remove those lines, or refresh the cart. |
| `409` | `price-changed` | At least one line's price or currency differs at Catalog from the price in the cart. The problem has `changes`: `[{ itemId, previousUnitPrice, unitPrice }]`. To accept the new prices, call `POST /api/v1/cart/refresh` and submit the new cart version. |
| `409` | `cart-already-checked-out` | Another checkout, with another key, already created an order from this cart version. The problem has `orderId`. |
| `422` | `cart-empty` | The customer has no cart, an expired cart, or an empty cart |
| `422` | `items-unavailable` | Catalog no longer sells a line: the product is not published, the variant is gone or inactive, or the product changed merchant. The problem has `itemIds`. |
| `422` | `idempotency-key-reused` | The key was used for a checkout with another body |
| `503` | `cart-unavailable` | Cart gave no usable answer. Comes with `Retry-After: 5`. |
| `503` | `catalog-unavailable` | Catalog gave no usable answer. Comes with `Retry-After: 5`. |
| `503` | (RFC 9110 `#section-15.6.4`) | The Order database is unavailable. Comes with `Retry-After: 5`. |

**Idempotency:**

- **Scope:** the key is scoped to the customer. Another customer's identical key is a different key.
- **Fingerprint:** the request's `cartVersion`.
- **Retention:** an accepted checkout keeps its key for the order's lifetime.
- **Concurrent duplicates:** two requests with the same key and body create one order. The later one answers `200` with it.
- **A lost answer:** repeat the request with the same key. A `200` returns the order in its current state.
- **After a terminal failure** (`CheckoutFailed`), a new attempt needs a new key.

**The price is fixed** by the Catalog reads of the accepted request. A later price change never changes the order. The system does not claim that a price cannot change between the read and the order's creation: the read is the accepted boundary.

## 4. List the caller's orders

`GET /api/v1/orders?page=1&pageSize=20` answers `200`. The caller's orders come newest first, with the repository's paging (`page` from 1, `pageSize` 1 to 100, default 20; another value answers `400`):

```json
{
  "items": [
    {
      "id": "0193c0a0-0000-7000-8000-000000000001", "orderNumber": "EC-0000000042", "status": "AwaitingPayment",
      "merchantTenantId": "0193b6a0-11aa-7bbb-8ccc-0d0e0f101112",
      "total": { "amount": 59.97, "currency": "EUR" }, "lineCount": 2,
      "createdAt": "2026-11-28T10:00:00+00:00", "updatedAt": "2026-11-28T10:00:01+00:00"
    }
  ],
  "page": 1, "pageSize": 20, "totalCount": 1
}
```

## 5. Read an order

`GET /api/v1/orders/{orderId}` answers `200` with `ETag: "<version>"`, or `404 order-not-found` for an unknown order or another customer's.

```json
{
  "id": "0193c0a0-0000-7000-8000-000000000001",
  "orderNumber": "EC-0000000042",
  "version": 2,
  "status": "AwaitingPayment",
  "failureReason": null,
  "closedReason": null,
  "merchantTenantId": "0193b6a0-11aa-7bbb-8ccc-0d0e0f101112",
  "currency": "EUR",
  "lines": [
    {
      "id": "0193c0a0-0000-7000-8000-0000000000a1",
      "productId": "0193b6a2-2222-7333-8444-555566667777",
      "variantId": "0193b6a2-2222-7333-8444-555566668888",
      "name": "Blue shirt", "sku": "BS-M",
      "options": [ { "key": "size", "value": "M" } ],
      "image": { "url": "https://cdn.example.com/a.jpg", "altText": "Front" },
      "quantity": 3,
      "unitPrice": { "amount": 19.99, "currency": "EUR" },
      "lineTotal": { "amount": 59.97, "currency": "EUR" }
    }
  ],
  "lineCount": 1,
  "subtotal": { "amount": 59.97, "currency": "EUR" },
  "total": { "amount": 59.97, "currency": "EUR" },
  "paymentDueAt": "2026-11-28T10:15:01+00:00",
  "payment": null,
  "history": [
    { "status": "Pending", "reason": null, "at": "2026-11-28T10:00:00+00:00" },
    { "status": "AwaitingPayment", "reason": null, "at": "2026-11-28T10:00:01+00:00" }
  ],
  "createdAt": "2026-11-28T10:00:00+00:00",
  "updatedAt": "2026-11-28T10:00:01+00:00"
}
```

**Fields:**

| Field | Meaning |
|---|---|
| `status` | **Open set.** `Pending`, `AwaitingPayment`, `CheckoutFailed`, `Cancelled`, `Expired`, `Confirmed` (since Phase 8: paid, and the stock committed). Treat an unknown value as not actionable. |
| `failureReason` | For `CheckoutFailed`, an open set: `InsufficientStock`, `ItemNotStocked`, `InventoryUnavailable`, `ReservationExpired`, `PaymentDeclined` (Phase 8). Otherwise `null`. |
| `closedReason` | For `Cancelled` and `Expired`, an open set: `CustomerRequested`, `PaymentWindowElapsed`, `ReservationExpired`. Otherwise `null`. |
| `lines` | **Immutable snapshots** taken from Catalog at checkout: name, SKU, options, the first image, the unit price. A later Catalog change never alters them. |
| `lineTotal`, `subtotal`, `total` | Computed by Order: `unitPrice × quantity`, then the sum. They are exact to 2 decimals and never rounded. `total` equals `subtotal`: no tax, shipping or discount exists. |
| `paymentDueAt` | For `AwaitingPayment`, until when the stock is reserved. Otherwise `null`, or the past deadline. |
| `payment` | `null` until the customer requests payment (section 6a). Then `{ "paymentId": "<id or null>", "requestedAt": "...", "payBy": "..." }`. `paymentId` is `null` until Payment has accepted the request; read the payment's details at `GET /api/v1/payments/{paymentId}` ([PAYMENT_API_CONTRACT.md section 4](PAYMENT_API_CONTRACT.md#4-read-a-payment)). |
| `history` | The status changes in order, oldest first |
| `version` | Increases with every status change, and once when payment is requested. It is the `ETag`. |

## 6a. Pay for an order

`POST /api/v1/orders/{orderId}/payment` with:

```json
{ "paymentMethod": "sim-approve" }
```

`paymentMethod` is a **synthetic payment method token**, 1 to 64 of `a-z 0-9 -`. Payments are simulated, so no card data is ever accepted. The simulated provider's tokens and their deterministic outcomes are listed in [ADR-034 section 4](../decisions/ADR-034-payment-service-design.md#4-the-provider-port-and-the-simulated-provider).

**What happens** (ADR-035 sections 2 to 5):

1. Order records the request and asks Payment to charge **the order's own total**, before `payBy` (`paymentDueAt` minus 2 minutes by default).
2. Payment reports its result through an event. On success, Order commits the reserved stock, and the order becomes **`Confirmed`**.
3. On a decline, the order becomes `CheckoutFailed` (`PaymentDeclined`), and its stock is released. A new attempt needs a new checkout.
4. Without a result by `paymentDueAt`, the order expires (`PaymentWindowElapsed`). **A charge that succeeds after the order closed is refunded automatically.**

| Status | When |
|---|---|
| `202` | The payment is requested, or was already requested with the same `paymentMethod`: a repeat is safe and answers the order in its current state, even once it is `Confirmed` or closed. The body is the order: read it again until it leaves `AwaitingPayment`. |
| `400` `validation-failed` | A missing or malformed `paymentMethod` |
| `404` `order-not-found` | An unknown order, or another customer's |
| `409` `order-not-payable` | The order is not `AwaitingPayment`. The problem has `status`. |
| `409` `payment-already-requested` | A payment was already requested with another `paymentMethod` |
| `409` `payment-window-elapsed` | `payBy` has passed; the order expires at `paymentDueAt` |

**Idempotency.** An order has at most one payment, so the order is the scope: no `Idempotency-Key` is needed. The fingerprint is `paymentMethod`, and the request is kept for the order's lifetime.

## 6. Cancel an order

`POST /api/v1/orders/{orderId}/cancel` takes no body.

| Status | When |
|---|---|
| `200` | The order was `AwaitingPayment` and is now `Cancelled` (`closedReason: CustomerRequested`), or it was already cancelled. The body is the order. A payment may still be in flight: a charge that succeeds afterwards is refunded automatically (ADR-035 section 7). |
| `404` `order-not-found` | An unknown order, or another customer's |
| `409` `order-not-cancellable` | Any other status, or an `AwaitingPayment` order whose payment has already succeeded (it is being confirmed). A `Pending` order is still being reserved, so read it again shortly. A `CheckoutFailed`, `Expired` or `Confirmed` order is closed or paid. The problem has `status`. |

**The reserved stock is released asynchronously,** after the cancellation is recorded. The order is cancelled at once: no payment can be collected for it afterwards (ADR-031 section 8).

## 7. Problems

| Status | Code | Meaning |
|---|---|---|
| `400` | `validation-failed` | A member or a header is invalid; `errors` names it |
| `400` | (RFC 9110 `#section-15.5.1`) | The body is malformed, has an unknown member, or a value of the wrong type |
| `401` | (empty body) | No valid token (section 2) |
| `403` | (empty body) | A token of an allowed audience that is not a customer's |
| `404` | `order-not-found` | No such order of the caller |
| `409` | `cart-version-mismatch`, `cart-has-unavailable-items`, `price-changed`, `cart-already-checked-out` | Section 3 |
| `409` | `order-not-cancellable` | Section 6 |
| `404` | `order-not-found` | Section 8: also the internal snapshot and notification context of an unknown order |
| `409` | `order-not-confirmed` | Section 8: the internal snapshot of an order that is not `Confirmed` |
| `409` | `order-not-payable`, `payment-already-requested`, `payment-window-elapsed` | Section 6a |
| `409` | `concurrency-conflict` | Concurrent changes to the order kept winning. Read it and try again. |
| `413` | (RFC 9110 `#section-15.5.14`) | The body is over 256 KiB |
| `422` | `cart-empty`, `items-unavailable`, `idempotency-key-reused` | Section 3 |
| `503` | `cart-unavailable`, `catalog-unavailable` | A dependency gave no usable answer. Comes with `Retry-After: 5`. |
| `503` | (RFC 9110 `#section-15.6.4`) | The Order database is unavailable. Comes with `Retry-After: 5`. |

Every problem has `type`, `title`, `status`, `instance` (`"<METHOD> <path>"`), `traceId` and `correlationId`.

## 8. Gateway

- **Development:** the Gateway routes `/api/v1/orders/**` on `localhost:7000` to the service (port 7106).
- **Internal paths are never routed:** every `/internal/**` path answers `404` at the Gateway. Order's two internal endpoints are called by Fulfillment and by Notification directly (service to service).

### The fulfillment snapshot (internal)

`GET /internal/v1/orders/{orderId}/fulfillment-snapshot` ([ADR-038](../decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md) section 1). It lets Fulfillment fetch what to pack for a confirmed order, because `OrderConfirmed` carries neither the lines nor the customer subject.

- **Caller:** a service token (`ec_ptype=service`) with
  - audience `order-api` (`Order:Authentication:ServiceAudience`)
  - scope `svc.order.fulfillment-snapshots`
  - a client in `Order:FulfillmentSnapshots:AllowedClientIds`: **empty by default, which denies everyone**; only `svc-` client IDs are accepted, and a different entry refuses the startup. Deployment configuration adds `svc-fulfillment`.
- **Refused:** `401` for no token or a token that fails validation (another audience, issuer, key, expiry), `403` for a user token, a missing scope or a client outside the allow-list.
- **Answers:**
  - `200` with the body below and `Cache-Control: no-store` (so does every problem of this endpoint)
  - `404 order-not-found`: no such order
  - `409 order-not-confirmed`: the order exists in another status. `Confirmed` is the only status with a snapshot.
- **Body:** `orderId`, `tenantId` (the merchant), `orderNumber`, `customerSubject`, `currency`, `confirmedAtUtc`, `orderVersion` and `lines[]` (`lineNumber`, `productId`, `variantId`, `sku`, `name`, `options[{key,value}]`, `quantity`), in line order. It carries no price, total, payment, reservation, image or idempotency data. The lines are the order's immutable snapshots, so a repeated call returns identical content.
- **The subject** crosses this one authenticated call and is never logged or put in a message.

### The notification context (internal)

`GET /internal/v1/orders/{orderId}/notification-context` ([ADR-043](../decisions/ADR-043-notification-recipient-resolution.md) section 1). It lets Notification name the customer of an order, because no event carries a customer subject. The read is a query on Order's read model: no domain, event or migration change.

- **Caller:** a service token (`ec_ptype=service`) with
  - audience `order-api` (`Order:Authentication:ServiceAudience`)
  - scope `svc.order.notification-context`
  - a client in `Order:NotificationContexts:AllowedClientIds`: **empty by default, which denies everyone**; only `svc-` client IDs are accepted, and a different entry refuses the startup. Deployment configuration adds `svc-notification`.
- **Refused:** `401` for no token or a token that fails validation (another audience, issuer, key, expiry), `403` for a user token, a missing scope (the fulfillment snapshot's scope included) or a client outside the allow-list.
- **Answers:**
  - `200` with the body below and `Cache-Control: no-store` (so does every problem of this endpoint)
  - `404 order-not-found`: no such order
  - the order is answered **in any status** (`Pending`, `AwaitingPayment`, `CheckoutFailed`, `Cancelled`, `Expired`, `Confirmed`): a notification about an earlier fact does not depend on the status at the time of the call
- **Body:** `orderId`, `tenantId` (the merchant), `orderNumber`, `customerSubject`, `status`, `currency`, `total` (a number, exact to 2 decimals) and `lineCount`. It carries no line, price per line, payment, reservation or idempotency data.
- **The subject** crosses this one authenticated call and is never logged or put in a message. Notification cross-checks `tenantId` against the event's.

## 9. Not provided

- **Cancellation or refund of a confirmed order:** a separate workflow (ADR-013 rule 6), with Fulfillment.
- **A second payment attempt** after a decline: the customer checks out again (ADR-035 section 2).
- **Guest checkout and multi-merchant checkout** (ADR-013 rule 8).
- **Shipping and billing addresses, tax, shipping costs, discounts and coupons:** no rule or service exists, and none is invented.
- **A merchant view of orders**, and **an administrative view**: later phases.
- **Restoring the cart** after a failed checkout. The cart is cleared when the order is created (ADR-032).

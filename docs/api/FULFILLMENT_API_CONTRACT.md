# Fulfillment API Contract

The HTTP API of the Fulfillment service. The cross-service conventions (problem details, `X-Correlation-ID`, paging, `ETag` and `If-Match`, the body limit) are in [README.md](README.md).

- **Status:** designed in Phase 9 (2026-12-05) and **implemented in Phase 9 M5**. This document is the contract the implementation is built and tested against (`tests/Fulfillment/EnterpriseCommerce.Fulfillment.IntegrationTests/Api/FulfillmentApiTests.cs`).
- **Decisions:**
  - [ADR-037](../decisions/ADR-037-fulfillment-service-design.md): the design
  - [ADR-038](../decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md): how a fulfillment is created
  - [ADR-039](../decisions/ADR-039-fulfillment-integration-events.md): the events
  - [ADR-025](../decisions/ADR-025-merchant-authorization-through-tenant-merchant-membership-verification.md): merchant authorization
- **Events:** [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md). **Design:** [PHASE_9_FULFILLMENT.md](../architecture/PHASE_9_FULFILLMENT.md).
- **Dependencies:**
  - Tenant & Merchant's internal membership verification ([TENANT_MERCHANT_API_CONTRACT.md](TENANT_MERCHANT_API_CONTRACT.md)), on every merchant request
  - Order's internal fulfillment snapshot (ADR-038 section 1), called by the intake worker only, never by a request

## 1. Summary

| Endpoint | Caller | Permission | Section |
|---|---|---|---|
| `GET /api/v1/fulfillment/tenants/{tenantId}/fulfillments` | Merchant member | `ViewFulfillments` | [3](#3-list-and-read-fulfillments) |
| `GET .../fulfillments/{fulfillmentId}` | Merchant member | `ViewFulfillments` | [3](#3-list-and-read-fulfillments) |
| `GET .../fulfillments/{fulfillmentId}/history` | Merchant member | `ViewFulfillments` | [3](#3-list-and-read-fulfillments) |
| `POST .../fulfillments/{fulfillmentId}/preparation` | Merchant member | `ProcessFulfillments` | [4](#4-work-a-fulfillment) |
| `POST .../fulfillments/{fulfillmentId}/packing` | Merchant member | `ProcessFulfillments` | [4](#4-work-a-fulfillment) |
| `PUT .../fulfillments/{fulfillmentId}/shipment` | Merchant member | `ProcessFulfillments` | [5](#5-register-and-amend-the-shipment) |
| `PUT .../fulfillments/{fulfillmentId}/shipment/tracking` | Merchant member | `ProcessFulfillments` | [5](#5-register-and-amend-the-shipment) |
| `POST .../fulfillments/{fulfillmentId}/dispatch` | Merchant member | `ProcessFulfillments` | [6](#6-dispatch-and-confirm-delivery) |
| `POST .../fulfillments/{fulfillmentId}/delivery` | Merchant member | `ConfirmDelivery` | [6](#6-dispatch-and-confirm-delivery) |
| `GET /api/v1/fulfillment/orders/{orderId}` | Storefront customer | the owner | [7](#7-the-customers-view) |
| `GET /health`, `/health/live`, `/health/ready`, `/health/outbox`, `/health/consumer`, `/health/intake` | Anonymous | none | [FULFILLMENT_OPERATIONS.md](../operations/FULFILLMENT_OPERATIONS.md) |

**Rules for every endpoint:**

- **There is no endpoint that creates a fulfillment, and none that cancels one.**
  - A fulfillment is created only from a confirmed order, by the intake (ADR-038).
  - Cancelling a paid order needs the refund workflow that does not exist yet (ADR-037 section 6).
- **The tenant comes from the route only, and is never proof** (ADR-014 rule 4).
  - Every merchant request is authorized by Tenant & Merchant's verdict for the token's subject, on every request, never cached.
  - Every read and write is scoped by the route's tenant: another tenant's fulfillment answers `404`.
- **A customer sees only their own order's fulfillment.** Its owner is the subject Order stated, fixed at creation. The route and the body never name a customer.
- **No price, total or address exists in this API.** A fulfillment carries no price, and the platform stores no shipping address (ADR-037 section 1).
- **Request bodies** are JSON of at most 64 KiB (`413` above it). A member that the contract does not define answers `400`, and so does malformed JSON.
- **Responses** carry `Cache-Control: no-store`. A fulfillment representation carries `ETag: "<version>"`.
- **`X-Correlation-ID`** is optional: 1 to 64 of `A-Z a-z 0-9 - _ . :`, and otherwise a new one is generated. It is echoed on the response, added to every problem, propagated to Tenant & Merchant, stored on every history row, and carried in Fulfillment's events.
- **Errors** are RFC 9457 problem details with `type` `https://errors.enterprisecommerce.example/fulfillment/<code>` (section 8). They never carry exception, SQL or dependency details.
- **No `Idempotency-Key` exists.** Every command is a state transition that is idempotent by its target state (section 2.3), and `If-Match` makes a retry safe.

## 2. Authorization and concurrency

### 2.1 Tokens

Fulfillment accepts two audiences, and **each route group accepts only its own.** Two JwtBearer authentication schemes implement this, `merchant` (audience `ec-merchant`) and `customer` (audience `ec-storefront`), each with its own single audience and each bound to its route group's policy. That is why a wrong-audience token answers `401` and not `403`. The fallback policy denies any endpoint without a policy.

| Route group | Audience (setting) | Also required |
|---|---|---|
| Merchant: `/api/v1/fulfillment/tenants/{tenantId}/...` | `ec-merchant` (`Fulfillment:Authentication:MerchantAudiences`) | `ec_ptype=user`, a non-empty `sub`, a client that is not a `svc-` client |
| Customer: `/api/v1/fulfillment/orders/{orderId}` | `ec-storefront` (`Fulfillment:Authentication:CustomerAudiences`) | `ec_ptype=user`, a non-empty `sub`, a client that is not a `svc-` client |

- **`401`:** no token, another audience (a merchant token on a customer route, a customer token on a merchant route, or a service token), another issuer, an unknown signing key, an expired token, or a token that is not `at+jwt`.
- **`403`:** a token of the route's own audience that is not a user's token.
- **Ignored:** tenant, role or customer claims a token might carry. The Gateway does not authorize; Fulfillment does, on every request.

### 2.2 Merchant permissions

The permission comes from the role in Tenant & Merchant's verdict (ADR-037 section 7):

| Permission | `MerchantOwner` | `MerchantAdmin` | `MerchantStaff` |
|---|---|---|---|
| `ViewFulfillments` (list, read, history) | yes | yes | yes |
| `ProcessFulfillments` (start, pack, register and amend the shipment, tracking, dispatch) | yes | yes | yes |
| `ConfirmDelivery` | yes | yes | no |

- **No active membership** in the tenant, or no such tenant: `404 tenant-not-found`.
- **An insufficient role:** `403 permission-denied`.
- **An unknown role** grants nothing.
- **No verdict** (Tenant & Merchant unreachable, a timeout, an unexpected answer, no service token, or no integration configured, which is allowed in Development only): `503 membership-unavailable` with `Retry-After: 5`. Nothing is read or written.

### 2.3 `If-Match`, `ETag` and repeats

- **Reads** return `ETag: "<version>"`. The version increases by one with every change of the fulfillment, **including changes that emit no event** (a start, a packing, a shipment registration, a tracking update).
- **Every merchant write requires `If-Match: "<version>"`.**
  - **No header:** `428 precondition-required`.
  - **A malformed, weak (`W/`) or wildcard tag, or a version that is not current:** `412 precondition-failed`. A malformed, weak or wildcard tag is always `412`, even on a repeat.
  - A successful write answers `200` with the new representation and the new `ETag`.
- **A repeat whose target state already holds is not an error.** Starting a fulfillment that is already `Preparing`, packing one that is `Packed`, dispatching one that is `Shipped`, confirming the delivery of one that is `Delivered`, and a shipment or tracking write that equals the current content, all answer **`200` with the current representation and change nothing:** no history row, no version increase, no event.
  - **A well-formed, strong but stale tag does not turn such a repeat into a `412`,** because the usual cause is a lost answer to the first, successful request. The header must still be present (`428` otherwise).
  - A repeat does not skip authorization: a role without the permission answers `403`.
- **The order of checks** on a write:
  1. the token (`401`, `403`)
  2. membership and permission (`404`, `403`, `503`)
  3. the route and body shape and limits (`400`, `413`)
  4. the `If-Match` header (`428`)
  5. the fulfillment of that tenant (`404 fulfillment-not-found`)
  6. under the row lock: a repeat (`200`), then the tag (`412`), then the transition's legality (`409 invalid-transition`, or `409 shipment-required`)
  - One exception to steps 2 and 3: **binding failures** of the body or the query (malformed JSON, an unknown member, a value of the wrong type) answer `400` before authorization, because ASP.NET Core binds them before the endpoint runs. They are not a leak, as they reveal nothing about the tenant or the fulfillment. Validation of the bound values (lengths, characters, filter values) still follows membership.
- **Two concurrent writes** of one fulfillment: one wins. The other re-reads under the lock and answers `200` if its target now holds, and otherwise `412`. A race that the database still resolves against a request answers `409 concurrency-conflict` after a bounded retry; read the fulfillment again.

## 3. List and read fulfillments

### 3.1 The fulfillment representation (merchant)

```json
{
  "id": "0193c1a0-0000-7000-8000-000000000001",
  "tenantId": "0193b6a0-11aa-7bbb-8ccc-0d0e0f101112",
  "orderId": "0193c0a0-0000-7000-8000-000000000001",
  "orderNumber": "EC-0000000042",
  "version": 6,
  "status": "Shipped",
  "orderConfirmedAt": "2026-12-05T10:00:03+00:00",
  "lines": [
    {
      "lineNumber": 1,
      "productId": "0193b6a2-2222-7333-8444-555566667777",
      "variantId": "0193b6a2-2222-7333-8444-555566668888",
      "sku": "BS-M",
      "name": "Blue shirt",
      "options": [ { "key": "size", "value": "M" } ],
      "quantity": 3
    }
  ],
  "lineCount": 1,
  "shipment": {
    "providerKind": "Manual",
    "status": "Dispatched",
    "carrierName": "Example Post",
    "trackingReference": "EX123456789",
    "note": "Fragile",
    "registeredAt": "2026-12-05T11:00:00+00:00",
    "dispatchedAt": "2026-12-05T12:30:00+00:00",
    "deliveredAt": null,
    "updatedAt": "2026-12-05T12:30:00+00:00"
  },
  "interventionRequired": false,
  "interventionReason": null,
  "createdAt": "2026-12-05T10:00:05+00:00",
  "updatedAt": "2026-12-05T12:30:00+00:00"
}
```

- **`status`** is an **open set:** `Pending`, `Preparing`, `Packed`, `Shipped`, `Delivered`, `Cancelled`. A client treats an unknown value as not actionable.
- **`lines`** are an immutable copy of the order's lines, taken once at creation. They carry no price.
- **`shipment`** is `null` until a shipment is registered.
  - `providerKind` is `Manual`, an open set (ADR-037 section 4).
  - `status` is `Registered`, `Dispatched` or `Delivered`.
  - **`trackingReference` is a reference the merchant entered. It is not proof of delivery,** and Fulfillment queries no carrier.
  - `note` is visible to merchants only.
- **`interventionRequired`** is `true` when Order closed an order after the goods were dispatched (ADR-037 section 6). `interventionReason` is an open set (`OrderCancelled`, `OrderExpired`). The fulfillment's status does not change.
- **Never in a merchant representation:** the customer subject, any actor subject, an address, a price.

### 3.2 List

`GET /api/v1/fulfillment/tenants/{tenantId}/fulfillments?status=&orderId=&page=&pageSize=`

- **The tenant's fulfillments, oldest first** (by creation time, then ID): the oldest confirmed orders are the first to work.
- **Filters:**
  - `status`: one exact status name, otherwise `400`
  - `orderId`: an exact order ID
- **Paging:** `page` starts at 1, `pageSize` is 20 by default and at most 100. An out-of-range or non-integer value answers `400`.
- **The answer** is `{ "items": [...], "page": 1, "pageSize": 20, "totalCount": 42 }`. An item is the summary:

```json
{
  "id": "0193c1a0-0000-7000-8000-000000000001",
  "orderId": "0193c0a0-0000-7000-8000-000000000001",
  "orderNumber": "EC-0000000042",
  "version": 6,
  "status": "Shipped",
  "lineCount": 1,
  "carrierName": "Example Post",
  "trackingReference": "EX123456789",
  "interventionRequired": false,
  "createdAt": "2026-12-05T10:00:05+00:00",
  "updatedAt": "2026-12-05T12:30:00+00:00"
}
```

### 3.3 Read and history

- `GET .../fulfillments/{fulfillmentId}` answers `200` with the representation and its `ETag`, or `404 fulfillment-not-found` for an unknown fulfillment or another tenant's.
- `GET .../fulfillments/{fulfillmentId}/history?page=&pageSize=` answers the transitions, **oldest first**, in the same paged shape:

```json
{
  "items": [
    { "action": "Create", "fromStatus": null, "toStatus": "Pending", "actorType": "System", "at": "2026-12-05T10:00:05+00:00", "detail": null },
    { "action": "StartPreparation", "fromStatus": "Pending", "toStatus": "Preparing", "actorType": "Merchant", "at": "2026-12-05T10:30:00+00:00", "detail": null }
  ],
  "page": 1, "pageSize": 20, "totalCount": 2
}
```

  - `action` is an open set: `Create`, `StartPreparation`, `MarkPacked`, `RegisterShipment`, `UpdateTracking`, `Dispatch`, `ConfirmDelivery`, `Close`, `FlagIntervention`.
  - `actorType` is `Merchant` or `System`. **The merchant user's subject is stored in the Fulfillment database and is never returned.**
  - `detail` is a short, bounded text, for example the closing event's type.

## 4. Work a fulfillment

`POST .../fulfillments/{fulfillmentId}/preparation` and `POST .../fulfillments/{fulfillmentId}/packing` take **no body** and need `ProcessFulfillments`.

| Request | From | To | Notes |
|---|---|---|---|
| `preparation` | `Pending` | `Preparing` | |
| `packing` | `Preparing` | `Packed` | |

- **`200`** with the representation and the new `ETag`: the transition happened, or its target already held (section 2.3).
- **`409 invalid-transition`** from any other status. The problem carries `currentStatus` (the fulfillment's current status) and `action`. (`status` is the problem's own HTTP status member, RFC 9457, so the extension cannot reuse the name.)
- Neither emits an integration event.

## 5. Register and amend the shipment

Both need `ProcessFulfillments` and `If-Match`.

### 5.1 `PUT .../fulfillments/{fulfillmentId}/shipment`

```json
{ "carrierName": "Example Post", "trackingReference": "EX123456789", "note": "Fragile" }
```

- **A full replacement of the shipment draft:** an absent optional member clears it. The provider is always `Manual` and cannot be sent.
- **Validation** (`400 validation-failed`, `errors` names each member):
  - `carrierName`: required, 1 to 100 characters, no control characters, no surrounding whitespace
  - `trackingReference`: optional, 1 to 64 of `A-Z a-z 0-9 -`
  - `note`: optional, at most 500 characters, no control characters other than line breaks
- **Allowed** while the fulfillment is `Packed` and its shipment is absent or `Registered`. It registers the shipment, or amends it. The status stays `Packed`.
- **`409 invalid-transition`** in any other status, including `Shipped`: a dispatched shipment is not amended (use the tracking update).

### 5.2 `PUT .../fulfillments/{fulfillmentId}/shipment/tracking`

```json
{ "trackingReference": "EX123456789" }
```

- **Replaces the tracking reference only** (required here, 1 to 64 of `A-Z a-z 0-9 -`). The carrier and the note are unchanged.
- **Allowed** while the fulfillment is `Packed` or `Shipped` and the shipment is not `Delivered`.
- **`409 shipment-required`** when no shipment is registered. **`409 invalid-transition`** in any other status.
- **Neither request emits an event.** `ShipmentDispatched` carries the final values at dispatch (ADR-039 section 1). A tracking update after dispatch changes the stored shipment and the version only.

## 6. Dispatch and confirm delivery

Both take **no body** and need `If-Match`.

| Request | Permission | From | To |
|---|---|---|---|
| `POST .../dispatch` | `ProcessFulfillments` | `Packed`, shipment `Registered` | `Shipped` (shipment `Dispatched`) |
| `POST .../delivery` | `ConfirmDelivery` (Owner, Admin) | `Shipped` | `Delivered` (shipment `Delivered`) |

- **`dispatch`:** `409 shipment-required` when no shipment is registered; `409 invalid-transition` from any other status. It emits `ShipmentDispatched`.
- **`delivery`:** `409 invalid-transition` from any other status. It emits `FulfillmentDelivered`. **Delivery is the merchant's claim** (ADR-037 section 5): no carrier, customer or timer confirms it.
- **`200`** with the representation and the new `ETag`: the transition happened, or its target already held. A repeat emits nothing.

## 7. The customer's view

`GET /api/v1/fulfillment/orders/{orderId}` with a storefront user token answers `200` with `ETag: "<version>"`, or `404 fulfillment-not-found`.

```json
{
  "orderId": "0193c0a0-0000-7000-8000-000000000001",
  "orderNumber": "EC-0000000042",
  "status": "Shipped",
  "lines": [
    { "lineNumber": 1, "sku": "BS-M", "name": "Blue shirt", "options": [ { "key": "size", "value": "M" } ], "quantity": 3 }
  ],
  "shipment": {
    "status": "Dispatched",
    "carrierName": "Example Post",
    "trackingReference": "EX123456789",
    "dispatchedAt": "2026-12-05T12:30:00+00:00",
    "deliveredAt": null
  },
  "history": [
    { "status": "Pending", "at": "2026-12-05T10:00:05+00:00" },
    { "status": "Preparing", "at": "2026-12-05T10:30:00+00:00" },
    { "status": "Packed", "at": "2026-12-05T11:00:00+00:00" },
    { "status": "Shipped", "at": "2026-12-05T12:30:00+00:00" }
  ],
  "updatedAt": "2026-12-05T12:30:00+00:00"
}
```

- **The owner is the token's `sub`,** compared with the subject Order stated at creation (ADR-037 section 7). No route, query or body names a customer.
- **`404 fulfillment-not-found`** covers an unknown order, **another customer's order,** and **an order whose fulfillment has not been created yet.** A customer who reads right after the confirmation may see `404` briefly: the fulfillment is created asynchronously after `OrderConfirmed` (ADR-038). The order's own status is at `GET /api/v1/orders/{orderId}` ([ORDER_API_CONTRACT.md](ORDER_API_CONTRACT.md)).
- **`shipment`** is `null` until the shipment is dispatched. A registered, undispatched shipment is a merchant draft and is never shown.
- **`history`** lists status changes only (status and time), oldest first. Shipment amendments, tracking updates, intervention flags, actors and details are never shown.
- **`status`** is an open set. `Cancelled` appears if Order closed the order before dispatch.
- **Never in a customer representation:** the merchant's note, tenant or role information, product and variant IDs, prices, actor subjects, intervention details.
- **`trackingReference` is a reference the merchant entered, not proof of delivery.**

## 8. Problems

| Status | Code | Meaning |
|---|---|---|
| `400` | `validation-failed` | A member, a query value or a path value is invalid; `errors` names it |
| `400` | (RFC 9110 `#section-15.5.1`) | The body is malformed, has an unknown member, or a value of the wrong type |
| `401` | (empty body) | No valid token for the route's audience (section 2.1) |
| `403` | (empty body) | A token of the route's audience that is not a user's token |
| `403` | `permission-denied` | The caller's role lacks the permission (section 2.2) |
| `404` | `tenant-not-found` | No active membership in the tenant, or no such tenant |
| `404` | `fulfillment-not-found` | No such fulfillment of the tenant or the customer |
| `409` | `invalid-transition` | The status does not allow the action. Extensions: `currentStatus`, `action`. |
| `409` | `shipment-required` | Dispatch or a tracking update without a registered shipment |
| `409` | `concurrency-conflict` | Concurrent changes kept winning. Read the fulfillment and try again. |
| `412` | `precondition-failed` | The `If-Match` tag is malformed, weak, a wildcard, or not current |
| `413` | (RFC 9110 `#section-15.5.14`) | The body is over 64 KiB |
| `428` | `precondition-required` | A write without `If-Match` |
| `503` | `membership-unavailable` | No membership verdict. Comes with `Retry-After: 5`. |
| `503` | (RFC 9110 `#section-15.6.4`) | The Fulfillment database is unavailable. Comes with `Retry-After: 5`. |

Every problem has `type`, `title`, `status`, `instance` (`"<METHOD> <path>"`), `traceId` and `correlationId`.

## 9. Gateway

- **Development:** the Gateway routes `/api/v1/fulfillment/**` on `localhost:7000` to the service (port 7108; the service's own HTTP port is 5108).
- **Internal paths are never routed:** every `/internal/**` path answers `404` at the Gateway. **Fulfillment has no internal endpoint.**
- **No BFF page calls this API yet.** The BFF's merchant and storefront clients are a later phase.

## 10. Not provided

- **Merchant cancellation of a fulfillment**, and **cancellation or refund of a confirmed order:** a separate workflow (ADR-013 rule 6; ADR-037 section 6).
- **Shipping addresses, labels, rates and carrier integrations:** no address model or carrier exists, and none is invented. Tracking is merchant-entered.
- **Partial shipments, split packages and returns:** one shipment per fulfillment, delivered in full.
- **Customer-confirmed delivery, delivery disputes and a delivery timer.**
- **Customer notifications:** the events are published (ADR-039), and Notification is a later phase.
- **A merchant's view of the actors** in the history: the user subjects stay inside Fulfillment's database.
- **An administrative view** across tenants.

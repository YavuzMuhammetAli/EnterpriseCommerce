# ADR-037: Fulfillment Service Design

- **Status:** Accepted (2026-12-05, by the project owner, with the Phase 9 plan)
- **Date:** 2026-12-05
- **Phase:** 9 (Fulfillment)
- **Related:**
  - [ADR-002](ADR-002-clean-architecture-per-service.md), [ADR-003](ADR-003-database-per-service.md) and [ADR-011](ADR-011-per-service-data-store-assignment.md): four layers, and Fulfillment's own SQL Server database
  - [ADR-009](ADR-009-selective-cqrs.md) and [ADR-010](ADR-010-no-mandatory-event-sourcing.md): selective CQRS, no event sourcing, no mediator
  - [ADR-013](ADR-013-saga-based-workflow-coordination.md): rule 4 (`OrderConfirmed` starts fulfillment) and rule 6 (cancelling a confirmed order is a separate workflow)
  - [ADR-014](ADR-014-logical-tenant-isolation.md): a tenant ID is not proof
  - [ADR-017](ADR-017-token-session-and-protocol-strategy.md): merchant and storefront user tokens, and `svc-` service clients, validated locally
  - [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md), [ADR-028](ADR-028-inventory-integration-events-and-shared-outbox-building-block.md) and [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md): the outbox and inbox building block
  - [ADR-025](ADR-025-merchant-authorization-through-tenant-merchant-membership-verification.md) and [ADR-026](ADR-026-inventory-service-design.md) section 10: per-request membership verification and the role-to-permission map that Fulfillment copies in shape
  - [ADR-034](ADR-034-payment-service-design.md): the Payment service, whose structure and write gate Fulfillment follows
  - [ADR-038](ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md): how a fulfillment is created from a confirmed order
  - [ADR-039](ADR-039-fulfillment-integration-events.md): Fulfillment's events and its consumer
- **Resolves:** the SERVICE_CATALOG section 8 responsibilities for Phase 9 ("shipment preparation and the shipment lifecycle", "fulfillment status and tracking information", "delivery updates"), and step 9 of the PROJECT_DECISIONS checkout flow ("Fulfillment and notification workflows begin").
- **Design and evidence:** [PHASE_9_FULFILLMENT.md](../architecture/PHASE_9_FULFILLMENT.md). **Contract:** [FULFILLMENT_API_CONTRACT.md](../api/FULFILLMENT_API_CONTRACT.md). **Events:** [FULFILLMENT_EVENTS.md](../events/FULFILLMENT_EVENTS.md).

## Context

- **Nothing reacts to a confirmed order yet.** Phase 8 ends the checkout in `Confirmed` (ADR-035 section 5), and `OrderConfirmed` v1 has no consumer except Payment's outcome record.
- **The platform has no shipping address.** Order stores none (ORDER_API_CONTRACT section 9: "Shipping and billing addresses ... no rule or service exists, and none is invented"). Phase 9 does not invent one.
- **No carrier integration exists,** and none is chosen. Payments are simulated and shipping is manual in the same spirit: the platform records what the merchant states.
- **Order owns the order lifecycle** (SERVICE_CATALOG section 8: Fulfillment "does not own the order lifecycle"). Cancelling or refunding a **confirmed** order is a separate workflow (ADR-013 rule 6), and it does not exist yet.
- **Two audiences read fulfillments.** Merchants work them (`ec-merchant` user tokens, authorized per request through Tenant & Merchant, ADR-025). Customers track their own order (`ec-storefront` user tokens, as in Cart, Order and Payment).
- **Money is not Fulfillment's concern.** A fulfillment needs the lines to pack, never their prices.

## Decision

### 1. Service and data ownership

- **Structure.** `EnterpriseCommerce.Fulfillment` uses the four-layer structure and its own SQL Server database `FulfillmentDatabase`. It reads no other service's database, and no other service's project is referenced.
- **Fulfillment owns:**
  - fulfillments, their immutable lines and their shipments
  - the append-only transition history
  - the order intakes and closure tombstones (ADR-038)
  - its outbox and processed-event records
- **Fulfillment never owns:**
  - orders, order statuses, prices, totals or payments
  - stock or reservations (Order committed them before confirming)
  - customer identities, or any address
- **Fulfillment stores references and copies.** It keeps the order ID and number, the merchant's tenant ID, the customer subject (for read authorization only), the currency, and the line snapshot copied once from Order at creation (ADR-038). **No price, unit amount or total is stored.**

### 2. The fulfillment aggregate

- **One `Fulfillment` per order,** enforced by a unique index on `OrderId`.
- **Fields:** `Id`, `TenantId`, `OrderId`, `OrderNumber`, `CustomerSubject`, `Currency`, `OrderConfirmedAt`, `Status`, `Version`, `CreatedAt`, `UpdatedAt`, and the intervention flag with its reason (section 6).
- **Immutable `Lines`,** 1 to 50 (Order's own limit): `LineNumber`, `ProductId`, `VariantId`, `Sku`, `Name`, `Options` and `Quantity`. A database trigger refuses any update or delete of a line, as Order's `TR_OrderLines_Immutable` does.
- **At most one `Shipment`,** and an append-only `Transitions` history (section 5).
- **`Version`** starts at 1 and increases by one with every change of the aggregate (a transition, a shipment registration or amendment, a tracking update, an intervention flag). It is the `ETag` and the concurrency token (section 8).
- **Domain events** (`IDomainEvent`, `IHasDomainEvents`) stay internal. The outbox mapper turns the four integration events of ADR-039 from them.

### 3. The lifecycle

`FulfillmentStatus` is `Pending → Preparing → Packed → Shipped → Delivered`, plus `Cancelled`. `Delivered` and `Cancelled` are terminal and never reopen.

| Action | From | To | Actor and permission | Integration event |
|---|---|---|---|---|
| Create (intake) | none | `Pending` | System: `OrderConfirmed` and the Order snapshot | `FulfillmentCreated` |
| StartPreparation | `Pending` | `Preparing` | Merchant, `ProcessFulfillments` | none |
| MarkPacked | `Preparing` | `Packed` | Merchant, `ProcessFulfillments` | none |
| RegisterShipment (create or amend) | `Packed`, shipment absent or `Registered` | `Packed` | Merchant, `ProcessFulfillments` | none |
| UpdateTracking | `Packed` or `Shipped`, shipment not `Delivered` | unchanged | Merchant, `ProcessFulfillments` | none |
| Dispatch | `Packed`, shipment `Registered` | `Shipped` | Merchant, `ProcessFulfillments` | `ShipmentDispatched` |
| ConfirmDelivery | `Shipped` | `Delivered` | Merchant, `ConfirmDelivery` | `FulfillmentDelivered` |
| Closure (`OrderCancelled` or `OrderExpired`) | `Pending`, `Preparing` or `Packed` | `Cancelled` | System | `FulfillmentCancelled` |
| Closure after dispatch | `Shipped` or `Delivered` | unchanged; intervention flag set | System | none (a metric and a warning log) |

**The rules:**

- **A repeated transition whose target already holds is an idempotent no-op:** it answers success with the current state, writes no history row, increases no version and emits no event.
- **Every other transition from a disallowed state is `InvalidTransition`.** The legal pairs are one table in `Fulfillment.Domain`, unit-tested exhaustively.
- **Terminal states never reopen.** A late or repeated closure changes nothing.
- **Every transition** appends a `FulfillmentTransitions` row in the same transaction as the change and its outbox rows. An append-only trigger refuses updates and deletes of the history.

### 4. The shipment

- **One shipment per fulfillment** (unique index on `FulfillmentId`), with: `ProviderKind`, `CarrierName`, `TrackingReference`, `Note`, `Status` (`Registered → Dispatched → Delivered`), `RegisteredAt`, `DispatchedAt`, `DeliveredAt`, `UpdatedAt`.
- **`ProviderKind` is `Manual` only.**
  - It is an extension point: a later carrier adapter would add a kind behind a port in the Application layer.
  - **No adapter interface exists now** (no unnecessary abstraction, CLAUDE.md). The first adapter's ADR defines it.
- **The merchant states every shipment fact:**
  - `CarrierName`: 1 to 100 characters, required.
  - `TrackingReference`: optional, at most 64 of `A-Z a-z 0-9 -`.
  - `Note`: optional, at most 500 characters, **merchant-only**: no customer endpoint and no event ever carries it.
- **A tracking reference is a reference the merchant entered, not proof of delivery.** Fulfillment does not query a carrier, and the documentation says so wherever the field appears.
- **The shipment follows the fulfillment:** `Dispatch` moves it to `Dispatched` and `ConfirmDelivery` to `Delivered`, in the same transaction as the fulfillment's own transition.

### 5. Manual delivery confirmation

- **Delivery is confirmed by the merchant,** by owner decision. No carrier callback, customer confirmation or timer confirms it.
- **The permission is narrower than processing:** `ConfirmDelivery` is held by `MerchantOwner` and `MerchantAdmin` only. A `MerchantStaff` member prepares, packs and dispatches, but a delivery claim, which a customer may rely on and which closes the fulfillment, needs a more trusted role.
- **The history records the actor.** Each transition row holds `Action`, `FromStatus`, `ToStatus`, `ActorType` (`Merchant` or `System`), `ActorSubject` (the merchant user's `sub`, stored in the Fulfillment database only), `CorrelationId`, `OccurredAt` and `Detail`. The actor subject is never returned by an API and never put in an event.

### 6. Closure, intervention, and no merchant cancel

- **Closure comes from Order's events** (`OrderCancelled`, `OrderExpired`), applied by the consumer of ADR-039 section 4.
  - Before dispatch (`Pending`, `Preparing`, `Packed`) the fulfillment becomes `Cancelled` and `FulfillmentCancelled` is emitted.
  - After dispatch (`Shipped`, `Delivered`) the fulfillment **does not change**: goods already left. It is flagged `InterventionRequired = true` with a reason, a history entry is written, a metric increments and a warning is logged. No event is emitted. A person decides what a closure of a shipped order means.
- **Both closure paths are defensive today.** Order never emits a closure after `OrderConfirmed` (ADR-038 section 5), so a closure can reach a fulfillment only if a future workflow (the cancellation of a confirmed order, ADR-013 rule 6) exists. The paths are implemented and tested, and documented as unreachable today.
- **There is no merchant cancel endpoint.** Cancelling a paid order needs the refund workflow of Order and Payment, which does not exist. A fulfillment cancelled by a merchant would leave a confirmed and charged order that nothing refunds. Phase 9 therefore offers no such action.

### 7. Two audiences and authorization

Fulfillment is the first service to accept both `ec-merchant` and `ec-storefront`. **Each route group's policy accepts only its own audience:** a merchant token on a customer route, and a customer token on a merchant route, answer `401`.

- **Two JwtBearer authentication schemes** implement this, **`merchant`** (the single audience `ec-merchant`) and **`customer`** (the single audience `ec-storefront`). Each route group's policy is bound to its own scheme. A wrong-audience token therefore fails authentication and answers `401`. With one scheme accepting both audiences it would pass authentication and fail the policy as `403`, so a single scheme is not allowed. The fallback policy denies every endpoint that names no policy.
- **Merchant routes** (`/api/v1/fulfillment/tenants/{tenantId}/...`):
  - policy `merchant-user` (scheme `merchant`): audience `ec-merchant`, `ec_ptype=user`, a non-empty `sub`, a client that is not a `svc-` client
  - then **membership verification per request**, never cached, at Tenant & Merchant (ADR-025), through Fulfillment's own service client `svc-fulfillment` (scope `svc.tenant-merchant.membership-verification`, audience `tenant-merchant-api`)
  - the tenant comes from the route only and is never proof (ADR-014 rule 4)
- **The permission map** (copied in shape from `Inventory.Application/Authorization/MerchantAuthorization.cs`):

  | Permission | `MerchantOwner` | `MerchantAdmin` | `MerchantStaff` |
  |---|---|---|---|
  | `ViewFulfillments` (list, read, history) | yes | yes | yes |
  | `ProcessFulfillments` (start, pack, register and amend shipment, tracking, dispatch) | yes | yes | yes |
  | `ConfirmDelivery` | yes | yes | no |

  An **unknown role grants nothing.**
- **Outcomes:** no active membership or no such tenant answers `404 tenant-not-found`; an insufficient role answers `403 permission-denied`; no verdict (Tenant & Merchant unreachable or unconfigured) answers `503 membership-unavailable` with `Retry-After: 5`, and nothing is read or written.
- **The customer route** (`GET /api/v1/fulfillment/orders/{orderId}`): policy `customer` (scheme `customer`), audience `ec-storefront`, `ec_ptype=user`, a non-empty `sub`, not a `svc-` client. The owner is the subject stated by Order's snapshot. **The subject comes from the token, never from the request.** Another customer's fulfillment, an unknown order, and an order whose fulfillment has not been created yet all answer `404 fulfillment-not-found`.
- **No internal Fulfillment endpoint exists.** Fulfillment calls two services (Tenant & Merchant's membership verification and Order's snapshot, ADR-038) and exposes no `/internal` route.
- **Merchant representations never contain the customer subject,** a pseudonymous identifier the merchant does not need. Customer representations never contain the note, the actor subjects or any intervention detail.

### 8. Concurrency and idempotency

- **`If-Match` is mandatory on every merchant write.** A missing header answers `428 precondition-required`, and a malformed, weak or wildcard tag, or a stale one, answers `412 precondition-failed` (Catalog's `EntityTags` rule, ADR-024 section 14). A successful write returns the new `ETag`.
- **A repeat whose target already holds** (section 3) answers `200` with the current representation **even when its well-formed, strong tag is stale**, because the most common cause of a stale tag on such a request is a lost answer to the first, successful request. The header must still be present (`428` otherwise), and a malformed, weak or wildcard tag is a client bug and always answers `412`, even for a repeat. A stale tag on a repeat is the only case in which a well-formed tag is not compared.
- **Locking.** Every write goes through `IFulfillmentWriteGate`, copied from Payment's `PaymentWriteGate` (ADR-034 section 6):
  - ReadCommitted, `SET LOCK_TIMEOUT 5000`
  - a locking read of the fulfillment row (`UPDLOCK, HOLDLOCK, ROWLOCK`), re-read and decided under the lock
  - a deadlock retry, a unique violation answered as a conflict, a SQL failure answered as `DataStoreUnavailableException` (`503`)
- **`Version` is the concurrency token,** and a shadow `rowversion` is a backstop. Two concurrent writes of one fulfillment: one wins, and the other re-reads under the lock. It answers `200` if its target now holds, and otherwise `412` (its tag is stale, because the version moved). A race that the database still resolves against a request answers `409 concurrency-conflict`.
- **The order of checks** on a write: authorization, then the request's shape and limits (`400`, which need no state), then the `If-Match` header (`428`), then the locking read, then the repeat rule (`200`), then the tag (`412`), then the transition's legality (`409 invalid-transition`). The API contract section 2.3 lists the same order.
- **No in-memory lock and no Redis lock** is used for correctness.

### 9. Persistence

`FulfillmentDatabase` holds these tables (EF Core migrations, UTC `datetimeoffset`, database time for every decision):

| Table | Holds |
|---|---|
| `Fulfillments` | The aggregate. Unique index `UX_Fulfillments_OrderId`; `IX_Fulfillments_TenantId_Status_CreatedAt` serves the merchant list. |
| `FulfillmentLines` | Primary key (`FulfillmentId`, `LineNumber`); an immutability trigger |
| `Shipments` | One row per fulfillment (`UX_Shipments_FulfillmentId`) |
| `FulfillmentTransitions` | The append-only history, with an identity key; a trigger refuses updates and deletes |
| `OrderIntakes` | The intake and the closure tombstone, with primary key `OrderId` (ADR-038) |
| `OutboxMessages`, `ProcessedEvents` | The building block's tables |

- **Check constraints back the domain rules:** the allowed statuses, the line and shipment limits, the supported currencies.
- **Migrations:** `InitialMessaging` (the outbox and inbox tables) and `FulfillmentSchema` (the rest). Their `Down` refuses while data exists, following Order's pattern.
- **No foreign key or reference to another service's database exists.**

### 10. Operations and observability

- **Deployment.** Fulfillment follows the repository convention: `dotnet run` on `https://localhost:7108` and `http://localhost:5108`, its own `FulfillmentDatabase` on the shared `sqlserver` container, and its topics in `kafka/topics.txt`. **There is no API container and no Dockerfile** (owner decision; Compose holds infrastructure only).
- **Health:** `/health/live`, `/health/ready` (the database is reachable and every migration is applied), `/health/outbox`, `/health/consumer` and `/health/intake`. Kafka is never part of readiness, and only readiness takes the service out of rotation.
- **Meter `EnterpriseCommerce.Fulfillment`,** with bounded tags only, never an ID: `fulfillment.created`, `fulfillment.transitions{action,outcome}`, `fulfillment.conflicts{action}`, `fulfillment.closures{fact,effect}`, `fulfillment.intake.attempts{outcome}`, `fulfillment.intake.pending` and `fulfillment.intake.oldest_pending_age_seconds`.
- **Logs:** `LoggerMessage` events in the range 8000 to 8199, which no service uses (checked against `src` before choosing). Never a token, a subject, a note or a request body.
- **Retention:** the outbox (7 days) and the processed events (30 days) use the building block's existing cleanup. **Fulfillments, lines, shipments, history and intakes have no destructive retention in Phase 9.** Their retention is a documented production gate (PHASE_9_FULFILLMENT.md section 9).

## Consequences

- **Positive:**
  - Every confirmed order gets exactly one fulfillment, and a merchant works it through an auditable, optimistic-concurrency-protected lifecycle.
  - The customer can track the order without learning anything the merchant entered privately.
  - Prices never leave Order, and the customer subject never leaves the databases and HTTP boundaries of Order and Fulfillment.
  - The structure, the write gate, the permission map and the messaging reuse accepted patterns. No new technology, package category or abstraction is introduced.
- **Negative:**
  - **Without an address, a merchant knows what to pack but not where to send it.** The lifecycle and the tracking record are real, but a real shipment needs an address model (a production gate).
  - Delivery is the merchant's claim. A customer cannot dispute it in Phase 9, and a tracking reference proves nothing.
  - A shipped order that Order later closes needs a human: the system flags it and does nothing else.
  - The service-token provider is the fourth copy of Inventory's. A building-block extraction is deferred.

## Alternatives considered

- **Merchant cancel of a fulfillment:** it would strand a charged, confirmed order with no refund path. Rejected until the cancellation workflow exists (ADR-013 rule 6).
- **Automatic delivery after a timer, or customer confirmation:** a timer asserts a fact nobody knows, and a customer confirmation adds a customer write endpoint and a dispute workflow. Rejected for Phase 9.
- **A carrier adapter port now:** with one manual kind and no carrier chosen, the interface would be speculative. Rejected; the `ProviderKind` column is the extension point.
- **`ConfirmDelivery` for every role that processes:** staff could close fulfillments that customers rely on. Rejected for the narrower permission.
- **Storing prices in the fulfillment:** it duplicates Order's money facts for no use. Rejected.
- **Exposing the customer subject to merchants:** it gives merchants a platform-wide pseudonymous identifier they do not need. Rejected.
- **One policy accepting both audiences on every route:** a merchant token would then reach customer routes whose ownership rule assumes a storefront user, and the reverse. Two policies, one per audience, make the wrong token a `401` at the boundary.

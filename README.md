# EnterpriseCommerce

A multi-tenant, multi-vendor e-commerce marketplace built with .NET 10 microservices. It is a long-term, portfolio-grade project, designed with production-inspired practices: clear service boundaries, data ownership, asynchronous integration, automated architecture rules and reproducible local infrastructure.

> **Status:**
>
> - **Phase 1** (repository and solution foundation) is complete and audited.
> - **Phase 2** (Identity) is implemented and tested locally:
>   - Phase 2.1 selected ASP.NET Core Identity with OpenIddict ([ADR-015](docs/decisions/ADR-015-identity-provider-aspnet-core-identity-and-openiddict.md)).
>   - Phase 2.2 accepted the authentication, token, session and browser client design ([ADR-016](docs/decisions/ADR-016-browser-client-architecture-backend-for-frontend.md) to [ADR-018](docs/decisions/ADR-018-account-security-tokens-and-security-email-delivery.md)).
>   - Phase 2.3 implemented it in slices S1 to S7.
> - **Phase 3** (Tenant & Merchant) is in progress: slices S1 (the service foundation and tenant provisioning), S2 (merchant membership management) and S3 (self-service merchant onboarding) are implemented ([PHASE_3_TENANT_MERCHANT.md](docs/architecture/PHASE_3_TENANT_MERCHANT.md)).
>
> See [Current status](#current-status).

## Architecture summary

- **Ten business microservices:** Identity, Tenant & Merchant, Catalog, Inventory, Cart, Order, Payment, Fulfillment, Notification and Admin. See the [Service Catalog](docs/architecture/SERVICE_CATALOG.md).
- **YARP API Gateway** as the single entry point. It is infrastructure only, with no business logic.
- **Database per service.** No service accesses another service's data store. Catalog uses MongoDB, and all other services use SQL Server. Cart additionally uses Redis, for acceleration only.
- **Selective Clean Architecture** in every service: Domain → Application → Infrastructure → Api, enforced by architecture tests.
- **REST** for synchronous calls. **Kafka (KRaft)** carries asynchronous integration events and commands. The **transactional outbox** and **sagas** are the accepted directions, and their implementation is deferred.
- **Logical tenant isolation.** A tenant claim is never authorization proof on its own.
- **MVP scope:** single-merchant checkout. Payments are **simulated**, and card data is never collected or stored.

## Key documents

| Document | Purpose |
|---|---|
| [PROJECT_DECISIONS.md](docs/architecture/PROJECT_DECISIONS.md) | **Canonical** consolidated architecture and technology decisions |
| [CLAUDE.md](CLAUDE.md) | Operational rules for AI-assisted development sessions (reading order, rules, verification) |
| [SERVICE_CATALOG.md](docs/architecture/SERVICE_CATALOG.md) | The ten business services and their responsibilities |
| [SOLUTION_STRUCTURE.md](docs/architecture/SOLUTION_STRUCTURE.md) | Repository layout, layer rules and naming |
| [Architecture Decision Records](docs/decisions/README.md) | Historical record of each decision (ADR-001 to ADR-023) |
| [PHASE_1_FINAL_AUDIT.md](docs/architecture/PHASE_1_FINAL_AUDIT.md) | Phase 1 audit results and findings |
| [PHASE_2_IDENTITY_DESIGN_BRIEF.md](docs/architecture/PHASE_2_IDENTITY_DESIGN_BRIEF.md) | Identity design scope and Phase 2.3 implementation progress |
| [PHASE_3_TENANT_MERCHANT.md](docs/architecture/PHASE_3_TENANT_MERCHANT.md) | Tenant & Merchant design and implementation progress |
| [IDENTITY_API_CONTRACT.md](docs/api/IDENTITY_API_CONTRACT.md) | Identity API contract (accepted Phase 2.2 revision) and API conventions |
| [PHASE_3_S2_MEMBERSHIP_MANAGEMENT.md](docs/architecture/PHASE_3_S2_MEMBERSHIP_MANAGEMENT.md) | Phase 3 S2: invitations, membership administration, the last-owner guarantee, audit |
| [PHASE_3_S3_SELF_SERVICE_ONBOARDING.md](docs/architecture/PHASE_3_S3_SELF_SERVICE_ONBOARDING.md) | Phase 3 S3: self-service merchant onboarding, the per-user limit, per-user idempotency |
| [TENANT_MERCHANT_API_CONTRACT.md](docs/api/TENANT_MERCHANT_API_CONTRACT.md) | Tenant & Merchant API contract (Phase 3 S1 to S3) |
| [PHASE_3_S4_EVENT_FLOW.md](docs/architecture/PHASE_3_S4_EVENT_FLOW.md) | Phase 3 S4 (designed, ADR-023 accepted, step 1 of 6 done): the first integration event, the transactional outbox and the relay |
| [Integration events](docs/events/README.md) | Event conventions (envelope, topics, versioning) and contracts: [TENANT_MERCHANT_EVENTS.md](docs/events/TENANT_MERCHANT_EVENTS.md), [INVENTORY_EVENTS.md](docs/events/INVENTORY_EVENTS.md) |
| [PHASE_5_INVENTORY.md](docs/architecture/PHASE_5_INVENTORY.md) | Phase 5: the Inventory service, its design, evidence, measurements and production gates |
| [INVENTORY_API_CONTRACT.md](docs/api/INVENTORY_API_CONTRACT.md) | Inventory API contract (merchant stock management, internal reservations) |
| [INVENTORY_OPERATIONS.md](docs/operations/INVENTORY_OPERATIONS.md) | Inventory operations: configuration, health, migrations, failure modes |
| [NOTIFICATION_OPERATIONS.md](docs/operations/NOTIFICATION_OPERATIONS.md) | Notification operations: configuration, health, metrics, runbooks (interventions, dead letters, provider outage, credential and key rotation), production activation |

## Technology stack

| Area | Technology |
|---|---|
| Runtime | .NET 10 (LTS), ASP.NET Core Web API |
| Data | Entity Framework Core, SQL Server, MongoDB |
| Caching | Redis |
| Messaging | Apache Kafka (KRaft mode) |
| Gateway | YARP |
| Logging and observability | Serilog *(in use)*; OpenTelemetry, Prometheus, Grafana, Loki *(planned)* |
| Testing | xUnit v3 |
| Local environment | Docker, Docker Compose |
| CI | GitHub Actions |

## Repository structure

```text
EnterpriseCommerce/
├── src/
│   ├── Gateway/EnterpriseCommerce.Gateway/            YARP gateway
│   ├── Services/Identity/
│   │   ├── EnterpriseCommerce.Identity.Api/           composition root, HTTP
│   │   ├── EnterpriseCommerce.Identity.Application/   use cases
│   │   ├── EnterpriseCommerce.Identity.Domain/        business rules (pure C#)
│   │   └── EnterpriseCommerce.Identity.Infrastructure/
│   ├── Services/TenantMerchant/                       Tenant & Merchant, same four layers
│   ├── Bff/EnterpriseCommerce.Bff/                    backend-for-frontend (one per front end)
│   └── BuildingBlocks/                                shared technical libraries (none yet)
├── tests/
│   ├── Identity/EnterpriseCommerce.Identity.UnitTests/
│   ├── Identity/EnterpriseCommerce.Identity.IntegrationTests/
│   ├── TenantMerchant/EnterpriseCommerce.TenantMerchant.UnitTests/
│   ├── TenantMerchant/EnterpriseCommerce.TenantMerchant.IntegrationTests/
│   ├── Bff/ and Gateway/                              BFF and Gateway tests
│   └── ArchitectureTests/EnterpriseCommerce.ArchitectureTests/
├── deploy/docker/                                     Compose file for local infrastructure
├── docs/                                              architecture, decisions, api, events, security, testing
├── .github/workflows/ci.yml
├── Directory.Build.props / Directory.Packages.props   shared build settings, central package versions
├── global.json                                        .NET SDK pin and test runner
└── EnterpriseCommerce.sln
```

## Prerequisites

- **.NET SDK 10.0.301** or a later 10.0 feature band (pinned in `global.json` with `rollForward: latestFeature`)
- **Docker Desktop** (or another Docker Engine) with **Docker Compose v2+**, running, for the infrastructure profiles
- **Git**
- About 5 GB of free RAM if you start all infrastructure profiles at once. Single profiles need much less.

## Initial setup

```bash
git clone <your-repository-url> EnterpriseCommerce
cd EnterpriseCommerce
dotnet restore EnterpriseCommerce.sln

# Local infrastructure credentials (placeholders; .env is gitignored)
cp deploy/docker/.env.example deploy/docker/.env
```

## Build

```bash
dotnet build EnterpriseCommerce.sln -c Release
```

Warnings are treated as errors. Code style (`.editorconfig`), analyzers and NuGet vulnerability auditing run on every build.

## Run the Identity API

```bash
dotnet run --project src/Services/Identity/EnterpriseCommerce.Identity.Api --launch-profile http
```

| Endpoint | Description |
|---|---|
| `http://localhost:5101/health` | Health check, returns `Healthy` |
| `http://localhost:5101/health/ready` | Readiness: database, keys, email adapter, background workers (status word only) |
| `http://localhost:5101/openapi/v1.json` | OpenAPI document (Development only) |

By default, Development uses ephemeral signing keys, so tokens end when Identity restarts. To keep them, and to rehearse the key rollover ([docs/security/IDENTITY_OPERATIONS.md](docs/security/IDENTITY_OPERATIONS.md)), generate a persisted development key ring outside the repository:

```bash
dotnet run deploy/dev/identity-dev-keys.cs -- init
. $env:USERPROFILE/.enterprisecommerce/identity-dev/identity-keys.ps1     # or: source ~/.enterprisecommerce/identity-dev/identity-keys.sh
```

## Run the Gateway

```bash
dotnet run --project src/Gateway/EnterpriseCommerce.Gateway --launch-profile http
```

| Endpoint | Description |
|---|---|
| `http://localhost:5000/health` | Gateway's own health check |
| `http://localhost:5000/identity/health` | Proxied to the Identity API (Development route, requires the Identity API to be running) |

The Development configuration also routes `storefront.localhost:7000`, `merchant.localhost:7000` and `admin.localhost:7000` to the three BFF deployments.

Routes are configured in the `ReverseProxy` section of `src/Gateway/EnterpriseCommerce.Gateway/appsettings*.json`. To point the Identity route elsewhere, override `ReverseProxy__Clusters__identity__Destinations__primary__Address`.

## Run the backend-for-frontend (BFF)

One codebase, three deployments (launch profiles `storefront`, `merchant` and `admin` on ports 7201 to 7203). Contract: [docs/api/BFF_API_CONTRACT.md](docs/api/BFF_API_CONTRACT.md).

```bash
dotnet run deploy/dev/bff-dev-keys.cs           # once: development client keys outside the repository
cd deploy/docker && docker compose --profile sqlserver --profile bff up -d --wait && cd ../..
dotnet user-secrets set ConnectionStrings:BffSessions "localhost:6380,password=<REDIS_SESSIONS_PASSWORD>" --project src/Bff/EnterpriseCommerce.Bff

# Identity, with the three BFF client registrations generated above:
. $env:USERPROFILE/.enterprisecommerce/bff-dev/identity-clients.ps1      # or: source ~/.enterprisecommerce/bff-dev/identity-clients.sh
dotnet run --project src/Services/Identity/EnterpriseCommerce.Identity.Api --launch-profile https
dotnet run --project src/Bff/EnterpriseCommerce.Bff --launch-profile storefront
dotnet run --project src/Gateway/EnterpriseCommerce.Gateway --launch-profile https
# Browse https://storefront.localhost:7000/bff/login
```

The BFF refuses to start unless the session Redis is reachable and uses `noeviction`. The browser flow through the Gateway needs a trusted local HTTPS certificate covering the `*.localhost` names: the default development certificate covers `localhost` only (finding I29 in [PHASE_2_2_AUTHENTICATION_FLOWS.md](docs/architecture/PHASE_2_2_AUTHENTICATION_FLOWS.md#117-implementation-findings-phase-23)).

## Run the Tenant & Merchant API

Ports: https 7102 and http 5102. Contract: [docs/api/TENANT_MERCHANT_API_CONTRACT.md](docs/api/TENANT_MERCHANT_API_CONTRACT.md).

```bash
cd deploy/docker && docker compose --profile sqlserver up -d --wait && cd ../..
dotnet user-secrets set ConnectionStrings:TenantMerchantDatabase "Server=localhost,1433;Database=EnterpriseCommerce_TenantMerchant;User Id=sa;Password=<MSSQL_SA_PASSWORD>;TrustServerCertificate=True" --project src/Services/TenantMerchant/EnterpriseCommerce.TenantMerchant.Api
TenantMerchant__Database__ApplyMigrationsAtStartup=true dotnet run --project src/Services/TenantMerchant/EnterpriseCommerce.TenantMerchant.Api --launch-profile https
```

- Tokens are validated against Identity at `https://localhost:7101/` (`TenantMerchant:Authentication:Issuer`), so Identity must run to call the API.
- No client may provision tenants until one is allow-listed: `TenantMerchant__Provisioning__AllowedClientIds__0=svc-<caller>`, plus a matching service client in Identity ([contract section 3](docs/api/TENANT_MERCHANT_API_CONTRACT.md#3-internal-api-service-callers)).
- Invitation acceptance asks Identity to verify the invitee's email. `dotnet run deploy/dev/bff-dev-keys.cs` generates the `svc-tenant-merchant` key and both sides' settings (`identity-clients.*` for Identity, `tenant-merchant-identity.*` for this API). Without them, acceptance answers `503` in Development.
- The Gateway's Development route forwards `https://localhost:7000/api/v1/tenants/**` to it.

## Run local infrastructure (Docker Compose profiles)

```bash
cd deploy/docker
docker compose --profile sqlserver up -d --wait      # SQL Server only
docker compose --profile mongodb up -d --wait        # MongoDB only
docker compose --profile redis up -d --wait          # Redis only (cache, allkeys-lru)
docker compose --profile bff up -d --wait            # BFF session Redis only (noeviction)
docker compose --profile kafka up -d --wait          # Kafka (KRaft) only
docker compose --profile all up -d --wait            # everything
docker compose --profile all ps
docker compose --profile all down                    # stop (add -v to delete data volumes)
```

No service starts without a profile. Images, ports, memory limits and connection details are in [deploy/docker/README.md](deploy/docker/README.md). Identity, Tenant & Merchant and Inventory use SQL Server, Tenant & Merchant and Inventory also Kafka, the BFF the session Redis, and Catalog MongoDB.

## Run tests

```bash
dotnet test --solution EnterpriseCommerce.sln -c Release
```

The suite contains unit tests (exception handling), integration tests (the real API pipeline in memory: health, OpenAPI, problem details) and architecture tests (layer dependency rules, forbidden technologies in inner layers, no cross-service references, naming). See [docs/testing](docs/testing/README.md).

## Current status

**Implemented (Phase 1):**

- Solution and repository standards: `.sln`, Central Package Management, nullable reference types, implicit usings, analyzers, warnings as errors, `.editorconfig`, LF line endings, and NuGet auditing.
- Identity service skeleton (four layers) with a health endpoint, OpenAPI, global exception handling (problem details), DI composition and structured logging (Serilog, compact JSON).
- YARP Gateway skeleton with a health endpoint and an example Identity route from configuration.
- Docker Compose profiles for SQL Server, MongoDB, Redis and Kafka (KRaft): pinned images, named volumes, health checks and memory limits.
- Unit, integration and architecture tests, and a GitHub Actions CI workflow.
- Architecture documentation and ADR-001 to ADR-014, with the consolidated decisions in [PROJECT_DECISIONS.md](docs/architecture/PROJECT_DECISIONS.md).
- Phase 1 final audit ([PHASE_1_FINAL_AUDIT.md](docs/architecture/PHASE_1_FINAL_AUDIT.md)).

**Decided (Phase 2.1 and 2.2, documentation):** the Identity provider is ASP.NET Core Identity with OpenIddict, using OAuth 2.0 and OpenID Connect ([ADR-015](docs/decisions/ADR-015-identity-provider-aspnet-core-identity-and-openiddict.md)). Every front end uses a backend-for-frontend ([ADR-016](docs/decisions/ADR-016-browser-client-architecture-backend-for-frontend.md)). The token, session and protocol strategy is in [ADR-017](docs/decisions/ADR-017-token-session-and-protocol-strategy.md), and account security tokens and security email delivery are in [ADR-018](docs/decisions/ADR-018-account-security-tokens-and-security-email-delivery.md).

**Implemented (Phase 2.3, Identity):** slices S1 to S7: persistence, authentication and tokens, registration and email confirmation, session revocation and password management, routing, account lifecycle, key rollover, operations, and the BFF. They are tested locally and not production-verified. Progress: [PHASE_2_IDENTITY_DESIGN_BRIEF.md](docs/architecture/PHASE_2_IDENTITY_DESIGN_BRIEF.md#phase-23-implementation-progress).

**Implemented (Phase 3 S1, Tenant & Merchant):** the service foundation with its own SQL Server database, and tenant provisioning.

- **Provisioning** creates the tenant, its merchant profile and the initial `MerchantOwner` membership in one transaction. It is idempotent, and only allow-listed service clients may call it.
- **The member API** is authorized from the service's own membership data.

**Implemented (Phase 3 S2, Tenant & Merchant):** merchant membership management ([ADR-021](docs/decisions/ADR-021-merchant-invitations-and-membership-administration.md)).

- **Invitations** carry a single-use token that is stored only as a hash. Acceptance requires Identity's verdict that the caller's verified email is the invited address.
- **Membership administration** (suspend, reactivate, remove, change roles) follows an explicit role matrix. It is serialized per tenant, so a tenant never loses its last active owner, even under concurrent requests.
- **Every change is audited** in the same transaction, append-only.

**Implemented (Phase 3 S3, Tenant & Merchant):** self-service merchant onboarding ([ADR-022](docs/decisions/ADR-022-self-service-tenant-onboarding.md)). A signed-in merchant-portal user creates a tenant and becomes its owner, within a per-user limit (one by default). Idempotency keys are scoped per user, and both rules hold under concurrent requests.

**Implemented (Phase 3 S4, Tenant & Merchant):** the first integration event, `TenantCreated` v1, written through a transactional outbox in both creation transactions and published to Kafka by a leader relay ([ADR-023](docs/decisions/ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md)). It has no consumer yet.

Naming and model: [ADR-020](docs/decisions/ADR-020-tenant-merchant-naming-and-tenant-merchant-cardinality.md).

**Implemented (Phase 4, Catalog):** the Catalog service on its own MongoDB database ([PHASE_4_CATALOG.md](docs/architecture/PHASE_4_CATALOG.md), [ADR-024](docs/decisions/ADR-024-catalog-service-design.md), [ADR-025](docs/decisions/ADR-025-merchant-authorization-through-tenant-merchant-membership-verification.md)).

- **Products** are single-document aggregates with variants (SKUs unique per tenant, list prices), attributes and media references. They follow a Draft, Published and Archived lifecycle with publication requirements.
- **Categories** are a platform taxonomy written by allow-listed service clients. **Brands** are tenant-scoped.
- **Merchant APIs** are authorized on every request by Tenant & Merchant's new internal membership verification.
- **Public discovery** returns published products only, with text, category, brand, tenant and attribute filters and bounded pagination.
- **No Catalog integration events yet:** the standalone MongoDB has no transactions for an outbox (ADR-024 section 13).
- Tested locally against MongoDB 8.0; not production-verified.

**Implemented (Phase 5, Inventory):** the Inventory service on its own SQL Server database ([PHASE_5_INVENTORY.md](docs/architecture/PHASE_5_INVENTORY.md), [ADR-026](docs/decisions/ADR-026-inventory-service-design.md), [ADR-027](docs/decisions/ADR-027-catalog-variant-verification-for-other-services.md), [ADR-028](docs/decisions/ADR-028-inventory-integration-events-and-shared-outbox-building-block.md)).

- **Stock per Catalog variant**, verified at Catalog when an item is created. Balances change only through explicit, reasoned movements in an append-only ledger. `0 ≤ reserved ≤ on hand` is enforced by the domain and by database constraints.
- **Merchant stock management**, authorized per request by Tenant & Merchant. Owner and Admin manage stock; Staff reads.
- **Reservations** for future checkout orchestration, through an internal API for allow-listed service clients:
  - atomic multi-line placement that never oversells under concurrency
  - idempotent creation, commit and release
  - expiry on database time by a multi-instance worker, and lazily
- **Events** (`StockLevelChanged` and the four reservation events) through the transactional outbox. The outbox code is now the shared `BuildingBlocks.Messaging`, also used by Tenant & Merchant.
- Tested locally against SQL Server 2022 and Kafka 4.4; not production-verified.

**Implemented (Phase 6, Cart):** one cart per storefront customer on SQL Server, with Catalog snapshots through the public product read, optimistic concurrency, expiry, and a Redis cache that is never needed for correctness ([PHASE_6_CART.md](docs/architecture/PHASE_6_CART.md), [ADR-029](docs/decisions/ADR-029-cart-service-design.md), [ADR-030](docs/decisions/ADR-030-cart-redis-cache-consistency.md)). Tested locally against SQL Server 2022 and Redis 8.8.

**Implemented (Phase 7, Order):** the Order service on its own SQL Server database ([PHASE_7_ORDER.md](docs/architecture/PHASE_7_ORDER.md), [ADR-031](docs/decisions/ADR-031-order-service-and-checkout-saga.md), [ADR-032](docs/decisions/ADR-032-cart-checkout-hand-off-to-order.md), [ADR-033](docs/decisions/ADR-033-order-integration-events-and-the-inbox-consumer.md)).

- **Checkout** of the customer's cart, idempotent per customer and key: a version-checked cart snapshot handed off by Cart, every price revalidated at Catalog, immutable line snapshots in exact money, and one all-or-nothing Inventory reservation.
- **A durable checkout saga** with leased steps on every instance, idempotent recovery after timeouts and crashes, release compensation, a payment-window deadline, and an operator requeue for stuck sagas.
- **Order events** (`OrderAwaitingPayment`, `OrderCancelled`, `OrderExpired`) through the shared outbox, and **the first event consumer**: Inventory's `ReservationExpired`, through the new inbox building block (deduplication, version selection, dead letters).
- Tested locally against SQL Server 2022 and Kafka; not production-verified.

**Implemented (Phase 8, Payment):** the Payment service on its own SQL Server database, and the completion of checkout in Order ([PHASE_8_PAYMENT.md](docs/architecture/PHASE_8_PAYMENT.md), [ADR-034](docs/decisions/ADR-034-payment-service-design.md), [ADR-035](docs/decisions/ADR-035-checkout-payment-and-order-confirmation.md), [ADR-036](docs/decisions/ADR-036-payment-events-and-multiple-inbox-consumers.md)).

- **Simulated payments only:** a charge and its refunds behind a provider port, with a deterministic, durable simulator chosen by synthetic method tokens. No card data exists anywhere, and the simulator is refused in `Production`.
- **Money-safe processing:** every provider operation has a stable key persisted before its first call; a timeout is reconciled by query and never taken as a failure; nothing is charged after the order's deadline; a lease-based worker on every instance; an operator requeue for payments that need intervention.
- **Checkout completion in Order:** the customer requests payment, Order asks Payment to charge the order's own total, and on `PaymentSucceeded` commits the reservation and confirms the order (`OrderConfirmed`). A decline fails the checkout; a success that arrives after the order closed is refunded.
- **Events both ways** (`PaymentSucceeded`, `PaymentFailed`; `OrderCancelled`, `OrderExpired`, `OrderConfirmed`) through the shared outbox and inbox, which now runs several consumers per service.
- Tested locally against SQL Server 2022 and Kafka, including an end-to-end suite of both services; not CI-verified until pushed, and not production-verified.

**Implemented (Phase 9, Fulfillment):** the Fulfillment service on its own SQL Server database, and Order's first internal endpoint ([PHASE_9_FULFILLMENT.md](docs/architecture/PHASE_9_FULFILLMENT.md), [ADR-037](docs/decisions/ADR-037-fulfillment-service-design.md), [ADR-038](docs/decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md), [ADR-039](docs/decisions/ADR-039-fulfillment-integration-events.md), [FULFILLMENT_API_CONTRACT.md](docs/api/FULFILLMENT_API_CONTRACT.md), [FULFILLMENT_EVENTS.md](docs/events/FULFILLMENT_EVENTS.md)).

- **A fulfillment per confirmed order:** created after `OrderConfirmed` by a durable intake that reads Order's snapshot over HTTP, with closure tombstones and an append-only history.
- **A manual lifecycle for merchants:** prepare, pack, register a shipment, dispatch and confirm delivery, with `If-Match` preconditions and per-request membership verification at Tenant & Merchant; a customer view of tracking and history.
- **Events** (`FulfillmentCreated`, `ShipmentDispatched`, `FulfillmentDelivered`, `FulfillmentCancelled`) through the shared outbox, and a consumer of Order's events through the shared inbox.
- Tested locally against SQL Server 2022 and Kafka, including an end-to-end suite of Order, Payment and Fulfillment; not CI-verified until pushed, and not production-verified. No shipping address exists yet, so a merchant cannot learn where to ship (a production gate).

**Implemented (Phase 10, Notification):** the Notification service on its own SQL Server database ([PHASE_10_NOTIFICATION.md](docs/architecture/PHASE_10_NOTIFICATION.md), [ADR-040](docs/decisions/ADR-040-notification-service-design.md) to [ADR-044](docs/decisions/ADR-044-notification-event-subscriptions.md), [NOTIFICATION_API_CONTRACT.md](docs/api/NOTIFICATION_API_CONTRACT.md), [NOTIFICATION_OPERATIONS.md](docs/operations/NOTIFICATION_OPERATIONS.md)).

- **Email delivery:** durable notifications with an append-only attempt history, a leased delivery worker, a retry and ambiguity policy, and a MailKit SMTP adapter behind a provider port.
- **Security emails:** Identity hands confirmation and password reset emails over an authenticated internal endpoint; the content is stored encrypted and transiently. Identity's development mail sink is retired.
- **Event-driven emails:** consumers of Order's, Payment's and Fulfillment's events (order confirmed and expired, payment declined, shipment dispatched and delivered, plus a merchant "new order" email), with recipients resolved at send time and a stale-fact rule.
- **Customer API:** the notification history and the preferences of customers and merchants.
- Tested locally against SQL Server 2022, Kafka and a scripted SMTP server, including the security-email and checkout end-to-end suites; not CI-verified until pushed, and not production-verified. No real SMTP provider has been verified (a production gate).

**Not implemented yet:**

- Invitation email delivery, merchant applications, subscriptions and usage (later Tenant & Merchant slices and Notification)
- A real payment provider, customer-requested refunds, shipping addresses and carrier integrations, a real email provider, refund and password-changed emails, and admin features
- Catalog integration events, a product image upload pipeline, and anonymous storefront browsing through the storefront BFF
- Further event consumers beyond Order's, Payment's, Fulfillment's and Notification's, and sagas beyond checkout
- Application containers and Dockerfiles
- OpenTelemetry, Prometheus, Grafana and Loki (planned as the observability phase)
- The last business service, Admin (only documented so far)

## Roadmap (indicative)

1. **Phase 1:** repository and solution foundation *(complete, audited)*
2. **Phase 2:** Identity design and implementation *(implemented and tested locally; production gates open, see [brief](docs/architecture/PHASE_2_IDENTITY_DESIGN_BRIEF.md))*
3. Observability foundation: OpenTelemetry, Collector, Prometheus, Grafana, Loki *(not started; Tenant & Merchant was authorized first)*
4. Tenant & Merchant *(Phase 3: S1 to S4 done)*, Catalog *(Phase 4)* and Inventory *(Phase 5)*: implemented and tested locally
5. Cart *(Phase 6)*, Order *(Phase 7)* and simulated Payment *(Phase 8)*: implemented and tested locally, completing single-merchant checkout
6. Fulfillment *(Phase 9)* and Notification *(Phase 10)*: implemented and tested locally; then Admin
7. Multi-merchant checkout

The order of later phases is subject to review.

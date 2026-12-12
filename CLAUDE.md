# CLAUDE.md: EnterpriseCommerce

The operational instruction manual for Claude Code sessions in this repository. Read it at the start of every session. **Architectural intent lives in the documents listed below. This file tells you how to work, and does not restate them.**

## Project identity

- **Product:** a portfolio-grade, enterprise-oriented, multi-tenant, multi-vendor e-commerce marketplace.
- **Stack:**
  - .NET 10 LTS, ASP.NET Core Web API, EF Core
  - SQL Server, MongoDB, Redis, Apache Kafka (KRaft)
  - YARP
  - Docker and Docker Compose
  - Serilog, with OpenTelemetry, Prometheus, Grafana and Loki planned
  - xUnit v3, GitHub Actions
- **Style:**
  - ten business microservices plus a YARP Gateway (infrastructure)
  - selective Clean Architecture and DDD, selective CQRS
  - database per service
  - Kafka integration events and commands (Confluent.Kafka, JSON with committed schemas), a transactional outbox ([ADR-023](docs/decisions/ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md)) and sagas (direction)
  - logical tenant isolation
- **Current phase:** Phase 1 (foundation) is **complete**. The Phase 1 final audit is done. **Phase 2 (Identity):** Phase 2.1 (provider selection: ASP.NET Core Identity with OpenIddict, [ADR-015](docs/decisions/ADR-015-identity-provider-aspnet-core-identity-and-openiddict.md)) is complete. Phase 2.2 (authentication flows and security design) is **complete and accepted**: [ADR-016](docs/decisions/ADR-016-browser-client-architecture-backend-for-frontend.md) (BFF), [ADR-017](docs/decisions/ADR-017-token-session-and-protocol-strategy.md) (tokens, sessions, protocol), [ADR-018](docs/decisions/ADR-018-account-security-tokens-and-security-email-delivery.md) (account security tokens and email), with rationale, residual risks and the required test plan in [docs/architecture/PHASE_2_2_AUTHENTICATION_FLOWS.md](docs/architecture/PHASE_2_2_AUTHENTICATION_FLOWS.md#11-decisions-and-implementation-plan). Phase 2.3 (Identity implementation, slices S1 to S7) is complete; do not reopen it unless a concrete integration defect requires it. See [docs/architecture/PHASE_2_IDENTITY_DESIGN_BRIEF.md](docs/architecture/PHASE_2_IDENTITY_DESIGN_BRIEF.md). **Phase 3 (Tenant & Merchant) is authorized and in progress**, in small vertical slices: S1 (service foundation and tenant provisioning) and S2 (merchant membership management: invitations, membership administration, the concurrent last-owner rule, audit; [ADR-021](docs/decisions/ADR-021-merchant-invitations-and-membership-administration.md), [docs/architecture/PHASE_3_S2_MEMBERSHIP_MANAGEMENT.md](docs/architecture/PHASE_3_S2_MEMBERSHIP_MANAGEMENT.md)) are complete. S3 (self-service merchant onboarding: the caller becomes the owner of a new tenant, a per-user limit, per-user idempotency; [ADR-022](docs/decisions/ADR-022-self-service-tenant-onboarding.md), [docs/architecture/PHASE_3_S3_SELF_SERVICE_ONBOARDING.md](docs/architecture/PHASE_3_S3_SELF_SERVICE_ONBOARDING.md)) is complete. S4 (the first integration event flow and the transactional outbox) is **complete**: [ADR-023](docs/decisions/ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md), with [docs/architecture/PHASE_3_S4_EVENT_FLOW.md](docs/architecture/PHASE_3_S4_EVENT_FLOW.md), [docs/events](docs/events/README.md) and the operations runbook [docs/operations/TENANT_MERCHANT_EVENT_RELAY.md](docs/operations/TENANT_MERCHANT_EVENT_RELAY.md). Both tenant creation paths write `TenantCreated` v1 through the outbox, and the relay publishes it to Kafka. Consumers and the inbox arrived with the first consumer, Order, in Phase 7 (ADR-033); membership events are still deferred (ADR-023 section 7). Naming and model: [ADR-020](docs/decisions/ADR-020-tenant-merchant-naming-and-tenant-merchant-cardinality.md). Design, decisions and progress: [docs/architecture/PHASE_3_TENANT_MERCHANT.md](docs/architecture/PHASE_3_TENANT_MERCHANT.md). Each later slice starts only when the owner authorizes it. **Phase 4 (Catalog) is complete** (2026-11-24, tested locally; not yet CI-verified; the first CI run's signing-key defect is fixed, see PHASE_4_CATALOG.md section 17): [ADR-024](docs/decisions/ADR-024-catalog-service-design.md) (Catalog design: MongoDB single-document aggregates, platform category taxonomy, tenant brands, no integration events yet), [ADR-025](docs/decisions/ADR-025-merchant-authorization-through-tenant-merchant-membership-verification.md) (per-request membership verification at Tenant & Merchant, shared token validation in `BuildingBlocks.Authentication`), with design, evidence, limitations and production gates in [docs/architecture/PHASE_4_CATALOG.md](docs/architecture/PHASE_4_CATALOG.md). Catalog publishes no integration events yet (no MongoDB outbox without a replica set). **Phase 5 (Inventory) is complete** (2026-11-24, tested locally against SQL Server 2022 and Kafka; not yet CI-verified): [ADR-026](docs/decisions/ADR-026-inventory-service-design.md) (Inventory design: per-variant balances, the movement ledger, reservations with expiry, idempotency, locking, merchant permissions), [ADR-027](docs/decisions/ADR-027-catalog-variant-verification-for-other-services.md) (Catalog's internal variant verification), [ADR-028](docs/decisions/ADR-028-inventory-integration-events-and-shared-outbox-building-block.md) (Inventory's events, per-aggregate ordering, and the outbox moved to `EnterpriseCommerce.BuildingBlocks.Messaging`, used by Tenant & Merchant too). Design, evidence, measurements and production gates: [docs/architecture/PHASE_5_INVENTORY.md](docs/architecture/PHASE_5_INVENTORY.md); operations: [docs/operations/INVENTORY_OPERATIONS.md](docs/operations/INVENTORY_OPERATIONS.md). Order (Phase 7) is its reservation caller and consumes `ReservationExpired`. **Phase 6 (Cart) is implemented** (2026-11-24, tested locally against SQL Server 2022 and Redis 8.8; not yet CI-verified): [ADR-029](docs/decisions/ADR-029-cart-service-design.md) (Cart design: one cart per storefront customer, single merchant, Catalog snapshots through the public product read, no stock reservation, optimistic concurrency, expiry), [ADR-030](docs/decisions/ADR-030-cart-redis-cache-consistency.md) (the Redis cache ordered by `rowversion`), contract [docs/api/CART_API_CONTRACT.md](docs/api/CART_API_CONTRACT.md), design, evidence, measurements and production gates [docs/architecture/PHASE_6_CART.md](docs/architecture/PHASE_6_CART.md), operations [docs/operations/CART_OPERATIONS.md](docs/operations/CART_OPERATIONS.md). Cart reserves no stock; since Phase 7 its only internal endpoints are the checkout hand-off for `svc-order` ([ADR-032](docs/decisions/ADR-032-cart-checkout-hand-off-to-order.md)). **Phase 7 (Order) is implemented** (2026-11-28, tested locally against SQL Server 2022 and Kafka; not yet CI-verified): [ADR-031](docs/decisions/ADR-031-order-service-and-checkout-saga.md) (Order design and the checkout saga: statuses `Pending` → `AwaitingPayment` → `Cancelled`/`Expired`, or `CheckoutFailed`; `Confirmed` since Phase 8; Catalog price revalidation, exact money, one all-or-nothing Inventory reservation, durable leased saga steps, release compensation, `Stuck` and requeue), [ADR-032](docs/decisions/ADR-032-cart-checkout-hand-off-to-order.md) (Cart's checkout snapshot and version-conditional completion), [ADR-033](docs/decisions/ADR-033-order-integration-events-and-the-inbox-consumer.md) (Order's events on `order.events`, and the inbox consumer building block in `BuildingBlocks.Messaging`: deduplication, version selection, dead letters). Contract [docs/api/ORDER_API_CONTRACT.md](docs/api/ORDER_API_CONTRACT.md), events [docs/events/ORDER_EVENTS.md](docs/events/ORDER_EVENTS.md), design, evidence, measurements and production gates [docs/architecture/PHASE_7_ORDER.md](docs/architecture/PHASE_7_ORDER.md), operations [docs/operations/ORDER_OPERATIONS.md](docs/operations/ORDER_OPERATIONS.md). **Phase 8 (Payment) is implemented** (2026-11-29, tested locally against SQL Server 2022 and Kafka, including an end-to-end suite of Order and Payment; not yet CI-verified): [ADR-034](docs/decisions/ADR-034-payment-service-design.md) (the Payment service: charge and refund by owner decision, a provider port with a deterministic, durable simulator refused in `Production`, the states `Initiated`, `Processing`, `Unresolved`, `Succeeded`, `Failed`, `RefundPending`, `Refunded`, `RequiresIntervention`, idempotency per client and key with one payment per order, leases and reconciliation by key), [ADR-035](docs/decisions/ADR-035-checkout-payment-and-order-confirmation.md) (Order requests the payment, charge first then commit, `Confirmed` only after a matching success and a committed reservation, `PaymentDeclined`, late successes refunded, cancellation while a payment is in flight), [ADR-036](docs/decisions/ADR-036-payment-events-and-multiple-inbox-consumers.md) (`PaymentSucceeded`/`PaymentFailed` on `payment.events`, `OrderConfirmed`, the consumers `order.payments` and `payment.orders`, several inbox consumers per service). Contract [docs/api/PAYMENT_API_CONTRACT.md](docs/api/PAYMENT_API_CONTRACT.md), events [docs/events/PAYMENT_EVENTS.md](docs/events/PAYMENT_EVENTS.md), design, evidence, measurements and production gates [docs/architecture/PHASE_8_PAYMENT.md](docs/architecture/PHASE_8_PAYMENT.md), operations [docs/operations/PAYMENT_OPERATIONS.md](docs/operations/PAYMENT_OPERATIONS.md). **Phase 9 (Fulfillment) is implemented** (2026-12-05, tested locally against SQL Server 2022 and Kafka, including an end-to-end suite of Order, Payment and Fulfillment; not yet CI-verified): [ADR-037](docs/decisions/ADR-037-fulfillment-service-design.md) (the Fulfillment service: one fulfillment per confirmed order with immutable lines, a manual shipment, the lifecycle `Pending` → `Preparing` → `Packed` → `Shipped` → `Delivered` and its append-only history, `If-Match` optimistic concurrency, per-request membership verification at Tenant & Merchant, a customer tracking view), [ADR-038](docs/decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md) (Order's first internal endpoint, the fulfillment snapshot for `svc-fulfillment`, and the durable, lease-based intake with closure tombstones), [ADR-039](docs/decisions/ADR-039-fulfillment-integration-events.md) (`FulfillmentCreated`, `ShipmentDispatched`, `FulfillmentDelivered` and `FulfillmentCancelled` on `fulfillment.events`, and the consumer `fulfillment.orders` of Order's events). Contract [docs/api/FULFILLMENT_API_CONTRACT.md](docs/api/FULFILLMENT_API_CONTRACT.md), events [docs/events/FULFILLMENT_EVENTS.md](docs/events/FULFILLMENT_EVENTS.md), design, evidence, measurements and production gates [docs/architecture/PHASE_9_FULFILLMENT.md](docs/architecture/PHASE_9_FULFILLMENT.md), operations [docs/operations/FULFILLMENT_OPERATIONS.md](docs/operations/FULFILLMENT_OPERATIONS.md). No shipping address exists yet (a production gate). The next phase starts only when the owner authorizes it.

## Mandatory reading order

Before implementing any feature or making any architectural change, read:

1. `CLAUDE.md` (this file)
2. [docs/architecture/PROJECT_DECISIONS.md](docs/architecture/PROJECT_DECISIONS.md), the canonical decisions
3. [docs/architecture/SERVICE_CATALOG.md](docs/architecture/SERVICE_CATALOG.md)
4. The relevant ADRs in [docs/decisions/](docs/decisions/README.md)
5. The relevant API contracts (`docs/api/`) and event contracts (`docs/events/`)
6. The relevant service-specific documentation

**If two documents contradict each other, stop and report the inconsistency. Do not guess.**

## Architectural rules

- **Layers:**
  - Domain → nothing
  - Application → Domain
  - Infrastructure → Application, Domain
  - Api → Application, Infrastructure

  Domain and Application never reference EF Core, SQL Server or MongoDB drivers, Kafka, Redis, ASP.NET Core, YARP or Serilog. This is enforced by `tests/ArchitectureTests`. Never weaken those tests to make a change pass.
- **Service ownership:**
  - a service never references another service's projects
  - the Gateway references no service and contains no business logic
- **Data:**
  - database per service, with no cross-service database access, ever
  - store mapping per [ADR-011](docs/decisions/ADR-011-per-service-data-store-assignment.md)
  - Redis is never a system of record
- **Tenancy:**
  - logical isolation ([ADR-014](docs/decisions/ADR-014-logical-tenant-isolation.md))
  - a tenant ID or token claim is **not** authorization proof, so every service authorizes tenant and resource access itself
  - gateway authorization never replaces service authorization
- **Messaging:**
  - domain events stay internal, and integration events are versioned contracts
  - consumers are idempotent
  - no sensitive data in messages
  - outbox, relay and consumer code only as designed in [ADR-023](docs/decisions/ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md); event contracts in [docs/events](docs/events/README.md)
  - no saga code before its design is approved ([ADR-013](docs/decisions/ADR-013-saga-based-workflow-coordination.md))
- **No forced Event Sourcing** ([ADR-010](docs/decisions/ADR-010-no-mandatory-event-sourcing.md)). **Selective CQRS** ([ADR-009](docs/decisions/ADR-009-selective-cqrs.md)).
- **BuildingBlocks:** technical code only, and only when there is a concrete need. Never shared domain models or business entities.
- **No unnecessary abstractions.** No generic repository per table, and no mediator without an approved decision.
- **No new microservices** and **no technology changes** (for example PostgreSQL, RabbitMQ or a new library category) without an architecture review and an ADR.
- **Payments are simulated.** Never collect, store or process raw card data.

## Coding standards

- Nullable reference types and implicit usings are on (via `Directory.Build.props`). Warnings are errors.
- **No unexplained suppression** of compiler or analyzer warnings. A suppression needs a justification comment and a review mention.
- Async methods accept and propagate `CancellationToken` where appropriate.
- Structured logging with Serilog message templates (`LoggerMessage` source generators where practical). Never log secrets, passwords, tokens or personal data unnecessarily.
- Package versions go **only** in `Directory.Packages.props` (Central Package Management). Before adding a package, evaluate its need, maintenance, compatibility and licensing.
- **No hard-coded secrets or connection strings.** Use configuration and environment variables. Local values live in the gitignored `deploy/docker/.env`.
- Validate input at the boundary. Errors use RFC 9457 problem details. Never leak exception details.
- Write meaningful tests: unit tests for domain and application logic, integration tests for API behaviour, and architecture tests for rules. Don't write tests that only inflate counts.
- Follow `.editorconfig` (LF line endings, file-scoped namespaces, `_camelCase` private fields). Namespaces follow project names (`EnterpriseCommerce.{Service}.{Layer}`).

## Git rules

- Never amend, rebase or rewrite existing commits without explicit approval. **Never force-push.**
- Never commit secrets (`.env` stays untracked) or broken code.
- Run the build and tests before every commit. Keep commits focused, with meaningful messages.
- **Commit only when asked.** Don't create a remote or push unless explicitly requested.

## Phase discipline

- Work only on the currently authorized phase. Never start a future phase automatically.
- Don't implement business functionality before its design is approved.
- When a decision is open (see PROJECT_DECISIONS section 13), present alternatives with trade-offs and wait for a decision. **Never decide silently.**
- Major architectural decisions need explicit approval and an ADR before implementation.

## Language rule

**All repository content is in English.** This covers code, identifiers, comments, XML docs, error messages, configuration descriptions, documentation, ADRs, API and event contracts, commit messages, Kafka topics and database objects. Conversation with the user may be in another language, but nothing written to the repository may be.

## Verification report (end of every task)

Report:

- files created
- files modified
- architectural decisions affected
- build result
- test result
- Docker validation result (if relevant)
- Git status
- remaining risks
- deferred work

**Never claim success without running the verification.** If a check couldn't run, say so.

## Commands

```bash
dotnet build EnterpriseCommerce.sln -c Release                      # must be 0 warnings / 0 errors
dotnet test --solution EnterpriseCommerce.sln -c Release            # Microsoft.Testing.Platform (set in global.json)
# with EC_TEST_KAFKA_RESTART_CONTAINER set (as in CI), add --max-parallel-test-modules 1: broker-restart tests break other Kafka suites in parallel

# SQL-backed integration tests run only when EC_TEST_SQLSERVER is set (they skip otherwise; CI requires them):
export EC_TEST_SQLSERVER='Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true'   # or the Compose sqlserver profile
dotnet tool restore                                                 # dotnet-ef (dotnet-tools.json)
dotnet tool run dotnet-ef migrations add <Name> --project src/Services/Identity/EnterpriseCommerce.Identity.Infrastructure --output-dir Persistence/Migrations --namespace EnterpriseCommerce.Identity.Infrastructure.Persistence.Migrations
dotnet tool run dotnet-ef migrations add <Name> --project src/Services/TenantMerchant/EnterpriseCommerce.TenantMerchant.Infrastructure --startup-project src/Services/TenantMerchant/EnterpriseCommerce.TenantMerchant.Infrastructure --output-dir Persistence/Migrations --namespace EnterpriseCommerce.TenantMerchant.Infrastructure.Persistence.Migrations
dotnet run --project src/Services/Identity/EnterpriseCommerce.Identity.Api --launch-profile https  # https://localhost:7101 (issuer; OpenIddict requires HTTPS)
dotnet run --project src/Services/TenantMerchant/EnterpriseCommerce.TenantMerchant.Api --launch-profile https  # https://localhost:7102 (validates Identity tokens)
dotnet run --project src/Services/Catalog/EnterpriseCommerce.Catalog.Api --launch-profile https  # https://localhost:7103 (MongoDB; validates Identity tokens)
dotnet run --project src/Services/Inventory/EnterpriseCommerce.Inventory.Api --launch-profile https  # https://localhost:7104 (SQL Server, Kafka; validates Identity tokens)
dotnet run --project src/Services/Cart/EnterpriseCommerce.Cart.Api --launch-profile https            # https://localhost:7105 (SQL Server, cache Redis; storefront tokens)
dotnet run --project src/Services/Order/EnterpriseCommerce.Order.Api --launch-profile https          # https://localhost:7106 (SQL Server, Kafka; calls Cart, Catalog, Inventory, Payment)
dotnet run --project src/Services/Payment/EnterpriseCommerce.Payment.Api --launch-profile https      # https://localhost:7107 (SQL Server, Kafka; simulated provider only)
dotnet run --project src/Services/Fulfillment/EnterpriseCommerce.Fulfillment.Api --launch-profile https  # https://localhost:7108 (SQL Server, Kafka; calls Order and Tenant & Merchant)
dotnet run --project src/Services/Notification/EnterpriseCommerce.Notification.Api --launch-profile https  # https://localhost:7109 (SQL Server, Kafka consumers, SMTP; calls Order, Tenant & Merchant and Identity)
dotnet tool run dotnet-ef migrations add <Name> --project src/Services/Inventory/EnterpriseCommerce.Inventory.Infrastructure --startup-project src/Services/Inventory/EnterpriseCommerce.Inventory.Infrastructure --output-dir Persistence/Migrations --namespace EnterpriseCommerce.Inventory.Infrastructure.Persistence.Migrations
dotnet tool run dotnet-ef migrations add <Name> --project src/Services/Cart/EnterpriseCommerce.Cart.Infrastructure --startup-project src/Services/Cart/EnterpriseCommerce.Cart.Infrastructure --output-dir Persistence/Migrations --namespace EnterpriseCommerce.Cart.Infrastructure.Persistence.Migrations
dotnet tool run dotnet-ef migrations add <Name> --project src/Services/Order/EnterpriseCommerce.Order.Infrastructure --startup-project src/Services/Order/EnterpriseCommerce.Order.Infrastructure --output-dir Persistence/Migrations --namespace EnterpriseCommerce.Order.Infrastructure.Persistence.Migrations   # EC_ORDER_DESIGN_CONNECTION names a design-time database
dotnet tool run dotnet-ef migrations add <Name> --project src/Services/Payment/EnterpriseCommerce.Payment.Infrastructure --startup-project src/Services/Payment/EnterpriseCommerce.Payment.Infrastructure --output-dir Persistence/Migrations --namespace EnterpriseCommerce.Payment.Infrastructure.Persistence.Migrations   # EC_PAYMENT_DESIGN_CONNECTION names a design-time database
dotnet tool run dotnet-ef migrations add <Name> --project src/Services/Fulfillment/EnterpriseCommerce.Fulfillment.Infrastructure --startup-project src/Services/Fulfillment/EnterpriseCommerce.Fulfillment.Infrastructure --output-dir Persistence/Migrations --namespace EnterpriseCommerce.Fulfillment.Infrastructure.Persistence.Migrations   # EC_FULFILLMENT_DESIGN_CONNECTION names a design-time database
dotnet tool run dotnet-ef migrations add <Name> --project src/Services/Notification/EnterpriseCommerce.Notification.Infrastructure --startup-project src/Services/Notification/EnterpriseCommerce.Notification.Infrastructure --output-dir Persistence/Migrations --namespace EnterpriseCommerce.Notification.Infrastructure.Persistence.Migrations   # EC_NOTIFICATION_DESIGN_CONNECTION names a design-time database
dotnet run --project src/Gateway/EnterpriseCommerce.Gateway --launch-profile http                  # http://localhost:5000
dotnet run --project src/Bff/EnterpriseCommerce.Bff --launch-profile storefront                      # https://localhost:7201 (also merchant, admin)

# Persisted development signing/encryption keys (outside the repo); then load the generated identity-keys.ps1/.sh:
dotnet run deploy/dev/identity-dev-keys.cs -- init          # stage | activate | prune rehearse the key rollover

# Kafka tests of the outbox relay (Compose profile kafka; the outage test stops and starts the broker container):
export EC_TEST_KAFKA=127.0.0.1:9094 EC_TEST_KAFKA_RESTART_CONTAINER=enterprisecommerce-kafka-1

# Catalog's MongoDB tests (Compose profile mongodb on 27018; each fixture creates and drops its own database):
export EC_TEST_MONGODB='mongodb://localdev:<MONGO_ROOT_PASSWORD from deploy/docker/.env>@127.0.0.1:27018/?authSource=admin'

# Inventory's opt-in local measurements (never in CI); rows appended to the named file:
export EC_TEST_MEASURE=true EC_TEST_MEASURE_OUTPUT=/tmp/inventory-measurements.md

# Cart's cache tests need the cache Redis (Compose profile redis); the restart test stops and starts the container:
export EC_TEST_REDIS_CACHE='127.0.0.1:6379,password=<REDIS_PASSWORD from deploy/docker/.env>' EC_TEST_REDIS_CACHE_RESTART_CONTAINER=enterprisecommerce-redis-1

# BFF tests need the session Redis (Compose profile bff, noeviction); browser tests also EC_TEST_BROWSERS=true:
export EC_TEST_REDIS_SESSIONS='127.0.0.1:6380,password=<REDIS_SESSIONS_PASSWORD from deploy/docker/.env>'

cd deploy/docker && cp .env.example .env                            # once
docker compose --profile <sqlserver|mongodb|redis|kafka> config --quiet
docker compose --profile <name> up -d --wait
docker compose --profile kafka wait kafka-init                      # with the kafka profile: the topics of kafka/topics.txt exist (exit 0)
docker compose --profile <name> down                                # same profile flags as for up
```

## Local environment notes

- Windows, Docker Desktop on WSL2. The Docker VM has about 3.8 GB of memory, so **start only the profiles you need**. The `all` profile does not fit as configured.
- A locally installed MongoDB uses port 27017. Use `MONGO_PORT=27018` for the Compose MongoDB.
- In Git Bash, prefix `docker compose exec` commands that pass container paths with `MSYS_NO_PATHCONV=1`.
- SQL-backed tests must also pass against the Compose SQL Server 2022 (`--profile sqlserver`), not only LocalDB: `EC_TEST_SQLSERVER='Server=127.0.0.1,1433;User ID=sa;Password=<from deploy/docker/.env>;TrustServerCertificate=true'`.
- Identity security emails in Development flow Identity to Notification to a local mail catcher (Identity's own development mail sink was retired in Phase 10, ADR-042 section 7). Start the catcher with `docker compose --profile mailsink up -d --wait`; load `identity-clients` before Identity (it sets `Identity__Notification__*`) and `notification-services` before Notification, both generated by `dotnet run deploy/dev/bff-dev-keys.cs`; run Notification with `Notification__Email__Provider=DevelopmentSink`, `Notification__Email__Host=localhost`, `Notification__Email__Port=1025`, `Notification__Email__Security=None` and a `Notification__Email__FromAddress`; read the mail at http://localhost:8025. Never commit those settings (an architecture test refuses a committed `DevelopmentSink`). Without the Notification client Identity does not drop emails: the handover fails permanently, is logged, and `/health/ready` reports Degraded.
- Identity needs `ConnectionStrings__IdentityDatabase` (environment or user secrets; never committed). In Development, `Identity__Database__ApplyMigrationsAtStartup=true` applies the migrations at startup.
- Tenant & Merchant needs `ConnectionStrings__TenantMerchantDatabase` (same rules; `TenantMerchant__Database__ApplyMigrationsAtStartup=true` in Development). Its provisioning allow-list `TenantMerchant__Provisioning__AllowedClientIds` is empty by default; never commit a test client to it. Self-service onboarding allows `TenantMerchant__Onboarding__MaxTenantsPerSubject` tenants per user (1 by default, 1 to 10).
- Tenant & Merchant's outbox relay publishes only with `TenantMerchant__Kafka__BootstrapServers` (for example `127.0.0.1:9094`). In Development without it the relay is disabled and events stay pending in `OutboxMessages`; outside Development the service refuses to start without a mutual-TLS broker. Settings, health (`/health/outbox`, never part of readiness), metrics and the halted-relay runbook: [docs/operations/TENANT_MERCHANT_EVENT_RELAY.md](docs/operations/TENANT_MERCHANT_EVENT_RELAY.md).
- Invitation acceptance verifies the invitee's email at Identity: Tenant & Merchant needs `TenantMerchant__IdentityVerification__*` (required outside Development; without it acceptance answers `503` in Development), and Identity needs the `svc-tenant-merchant` client in `Identity__AccountVerification__AllowedClientIds`. `dotnet run deploy/dev/bff-dev-keys.cs` generates both (keys outside the repo); never commit either.
- Catalog needs `ConnectionStrings__CatalogDatabase` (a MongoDB connection string; environment or user secrets, never committed). It creates its indexes itself at startup and refuses writes until they exist. Merchant requests need `Catalog__MembershipVerification__*` (required outside Development; without it merchant requests answer `503` in Development), and Tenant & Merchant needs `svc-catalog` in `TenantMerchant__MembershipVerification__AllowedClientIds`. `dotnet run deploy/dev/bff-dev-keys.cs` generates both. The taxonomy allow-list `Catalog__Taxonomy__AllowedClientIds` is empty by default; never commit a test client to it. Operations: [docs/operations/CATALOG_OPERATIONS.md](docs/operations/CATALOG_OPERATIONS.md).
- Inventory needs `ConnectionStrings__InventoryDatabase` (same rules; `Inventory__Database__ApplyMigrationsAtStartup=true` in Development). Merchant requests need `Inventory__ServiceClient__*` and `Inventory__MembershipVerification__*`, item creation `Inventory__CatalogVerification__*` (all required outside Development; without them those requests answer `503` in Development). Tenant & Merchant needs `svc-inventory` in `TenantMerchant__MembershipVerification__AllowedClientIds`, Catalog in `Catalog__VariantVerification__AllowedClientIds`; `dotnet run deploy/dev/bff-dev-keys.cs` generates all of it (`inventory-services.ps1/.sh`). The reservation allow-list `Inventory__Reservations__AllowedClientIds` is empty by default; never commit a test client to it. The relay publishes only with `Inventory__Kafka__BootstrapServers`; on a broker created before Phase 5, run `docker compose --profile kafka run --rm kafka-init` once for `inventory.events`. Operations: [docs/operations/INVENTORY_OPERATIONS.md](docs/operations/INVENTORY_OPERATIONS.md).
- Cart needs `ConnectionStrings__CartDatabase` (same rules; `Cart__Database__ApplyMigrationsAtStartup=true` in Development) and, with the cache on (the default), `ConnectionStrings__CartCache` (the `redis` profile; `Cart__Cache__Enabled=false` runs without it). Outside Development it needs `Cart__Catalog__BaseAddress` (Catalog's own HTTPS address; the Development default is `https://localhost:7103/`). It accepts storefront user tokens only (`ec-storefront`) and calls Catalog's public product read anonymously, so it needs no service client or allow-list. Operations: [docs/operations/CART_OPERATIONS.md](docs/operations/CART_OPERATIONS.md).
- Order needs `ConnectionStrings__OrderDatabase` (same rules; `Order__Database__ApplyMigrationsAtStartup=true` in Development) and its service client `Order__ServiceClient__*` (required outside Development, with HTTPS `Order__Cart__BaseAddress`, `Order__Catalog__BaseAddress` and `Order__Inventory__BaseAddress`; the Development defaults are 7105, 7103 and 7104). `dotnet run deploy/dev/bff-dev-keys.cs` registers `svc-order` at Identity (scopes `svc.inventory.reservations`, `svc.cart.checkout`) and generates `order-services.ps1/.sh`, Cart's allow-list (`cart-checkout.ps1/.sh`) and Inventory's (`inventory-services.ps1/.sh`). Both allow-lists are empty in committed configuration; never commit a client to them. Order also serves `GET /internal/v1/orders/{orderId}/fulfillment-snapshot` to `svc-fulfillment` only (scope `svc.order.fulfillment-snapshots`, audience `order-api`, the allow-list `Order:FulfillmentSnapshots:AllowedClientIds`, empty by default; [ADR-038](docs/decisions/ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md)). Events and the `ReservationExpired` consumer need `Order__Kafka__BootstrapServers`; without it in Development both are disabled and the saga's own deadline still ends expired reservations. On a broker created before Phase 7, run `docker compose --profile kafka run --rm kafka-init` once for `order.events` and `order.inventory-reservations.dlt`. A stuck saga needs an operator requeue: [docs/operations/ORDER_OPERATIONS.md](docs/operations/ORDER_OPERATIONS.md) section 5. Since Phase 8 Order also needs `Order__Payment__BaseAddress` (HTTPS, required outside Development; Development default 7107), `svc-order` gets the scope `svc.payment.payments`, and Payment's results arrive through the second consumer `order.payments` (`Order__PaymentConsumer__*`): without Kafka no order is confirmed, and paid orders expire at their deadline and are refunded.
- Payment needs `ConnectionStrings__PaymentDatabase` (same rules; `Payment__Database__ApplyMigrationsAtStartup=true` in Development) and `Payment__Provider__Kind=Simulated` (set in `appsettings.Development.json`; there is no default, and `Simulated` is refused in `Production`). Its allow-list `Payment__Payments__AllowedClientIds` is empty in committed configuration; `dotnet run deploy/dev/bff-dev-keys.cs` generates `payment-services.ps1/.sh` with `svc-order`. Never commit a client to it. The relay and the `payment.orders` consumer need `Payment__Kafka__BootstrapServers`; on a broker created before Phase 8, run `docker compose --profile kafka run --rm kafka-init` once for `payment.events`, `order.payments.dlt` and `payment.orders.dlt`. A payment that requires intervention needs the operator requeue of [docs/operations/PAYMENT_OPERATIONS.md](docs/operations/PAYMENT_OPERATIONS.md) section 5.
- Fulfillment needs `ConnectionStrings__FulfillmentDatabase` (same rules; `Fulfillment__Database__ApplyMigrationsAtStartup=true` in Development) and its service client `Fulfillment__ServiceClient__*`, with `Fulfillment__MembershipVerification__BaseAddress` (Tenant & Merchant) and `Fulfillment__OrderSnapshots__BaseAddress` (Order); all are required outside Development, where the defaults are 7102 and 7106. `dotnet run deploy/dev/bff-dev-keys.cs` registers `svc-fulfillment` at Identity (scopes `svc.tenant-merchant.membership-verification`, `svc.order.fulfillment-snapshots`) and generates `fulfillment-services.ps1/.sh`, Tenant & Merchant's allow-list entry (`tenant-merchant-identity.ps1/.sh`) and Order's (`order-services.ps1/.sh`). Order's allow-list `Order__FulfillmentSnapshots__AllowedClientIds` is empty in committed configuration; never commit a client to it. The consumer `fulfillment.orders` and the relay need `Fulfillment__Kafka__BootstrapServers`; without it in Development both are disabled, no fulfillment is created and events stay pending in `OutboxMessages`. On a broker created before Phase 9, run `docker compose --profile kafka run --rm kafka-init` once for `fulfillment.events` and `fulfillment.orders.dlt`. A rejected intake needs the operator requeue of [docs/operations/FULFILLMENT_OPERATIONS.md](docs/operations/FULFILLMENT_OPERATIONS.md) section 5.
- Notification needs `ConnectionStrings__NotificationDatabase` (same rules; `Notification__Database__ApplyMigrationsAtStartup=true` in Development) and `Notification__Email__*`: outside Development `Provider=Smtp` with `Host`, `Port`, `Security`, `FromAddress`, `Username` and the secret `Notification__Email__Secret` (environment or a secret store only), and in Development a local sink (`docker compose --profile mailsink up -d --wait`, `Provider=DevelopmentSink`, `Host=localhost`, `Port=1025`, `Security=None`, read at http://localhost:8025; refused outside Development; without a provider notifications wait for an operator). It calls Order, Tenant & Merchant and Identity as `svc-notification`: `Notification__ServiceClient__*` and the three base addresses (`Notification__OrderContexts__*`, `Notification__MerchantRecipients__*`, `Notification__RecipientAddresses__*`) are required outside Development, and `dotnet run deploy/dev/bff-dev-keys.cs` registers `svc-notification` and `svc-identity` at Identity and generates `notification-services.ps1/.sh` plus the matching entries for Identity (`identity-clients`), Order (`order-services`) and Tenant & Merchant (`tenant-merchant-identity`). Every allow-list (`Notification__SecurityEmails__AllowedClientIds`, `Order__NotificationContexts__AllowedClientIds`, `TenantMerchant__NotificationRecipients__AllowedClientIds`, `Identity__NotificationRecipients__AllowedClientIds`) is empty in committed configuration; never commit a client to it. The three consumers (`notification.orders`, `notification.payments`, `notification.fulfillments`) and their dead letters need `Notification__Kafka__BootstrapServers`; without it in Development they are disabled and no order, payment or fulfillment email is created (security emails still work). On a broker created before Phase 10, run `docker compose --profile kafka run --rm kafka-init` once for `notification.orders.dlt`, `notification.payments.dlt` and `notification.fulfillments.dlt`. Outside Development it needs a shared Data Protection key ring (`Notification__DataProtection__KeyDirectory`, `KeyEncryptionCertificatePath` and its passphrase, never committed) and `Notification__SecurityEmails__AllowedLinkOrigins`; in Development the framework's per-user key store is used. Rollout order outside Development: Notification before Identity. Operations and runbooks: [docs/operations/NOTIFICATION_OPERATIONS.md](docs/operations/NOTIFICATION_OPERATIONS.md).
- The checkout end-to-end tests (`tests/EndToEnd/EnterpriseCommerce.Checkout.EndToEndTests`) need both `EC_TEST_SQLSERVER` and `EC_TEST_KAFKA`; they host Order, Payment and Fulfillment in one process, each API project under its own extern alias.
- `dotnet ef migrations add` puts the model snapshot under a namespace-derived folder when `--namespace` is used. Move it into `Persistence/Migrations` and delete the generated folder.
- The Phase 1 audit findings and open items are in [docs/architecture/PHASE_1_FINAL_AUDIT.md](docs/architecture/PHASE_1_FINAL_AUDIT.md).
- Identity operations (account lifecycle, retention, key rollover, Data Protection, health, metrics) are in [docs/security/IDENTITY_OPERATIONS.md](docs/security/IDENTITY_OPERATIONS.md).

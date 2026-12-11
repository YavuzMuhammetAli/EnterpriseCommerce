# Architecture Decision Records

Each ADR records one significant decision: its context, the decision itself, its consequences and the alternatives that were considered. ADRs are historical records. Once accepted, their decision text is not rewritten. A changed decision gets a new ADR that supersedes or amends the old one, and the old ADR's status line points to the new one.

The consolidated, current view of all decisions is [PROJECT_DECISIONS.md](../architecture/PROJECT_DECISIONS.md).

| ADR | Title | Status | Superseded / amended by |
|---|---|---|---|
| [ADR-001](ADR-001-microservices-architecture.md) | Microservices Architecture | Accepted | |
| [ADR-002](ADR-002-clean-architecture-per-service.md) | Clean Architecture per Service | Accepted | |
| [ADR-003](ADR-003-database-per-service.md) | Database per Service | Accepted | |
| [ADR-004](ADR-004-sql-server-and-mongodb-selection.md) | SQL Server and MongoDB Selection | Accepted (rule 2 superseded) | ADR-011 |
| [ADR-005](ADR-005-kafka-for-asynchronous-communication.md) | Kafka for Asynchronous Communication | Accepted (amended; deferred items resolved) | ADR-012; ADR-023 (client library, reliable publishing) |
| [ADR-006](ADR-006-redis-usage-boundaries.md) | Redis Usage Boundaries | Accepted (rule 4 superseded) | ADR-011 |
| [ADR-007](ADR-007-yarp-api-gateway.md) | YARP API Gateway | Accepted | |
| [ADR-008](ADR-008-docker-compose-first.md) | Docker Compose First | Accepted | |
| [ADR-009](ADR-009-selective-cqrs.md) | Selective CQRS | Accepted | |
| [ADR-010](ADR-010-no-mandatory-event-sourcing.md) | No Mandatory Event Sourcing | Accepted | |
| [ADR-011](ADR-011-per-service-data-store-assignment.md) | Per-Service Data Store Assignment | Accepted | |
| [ADR-012](ADR-012-transactional-outbox-and-asynchronous-commands.md) | Transactional Outbox and Asynchronous Commands | Accepted (direction; deferred items resolved) | ADR-023 (implementation design) |
| [ADR-013](ADR-013-saga-based-workflow-coordination.md) | Saga-Based Workflow Coordination | Accepted (direction; rule 3 amended, checkout design done, rule 4 read for simulated charges) | ADR-031 (rule 3 states, checkout saga design); ADR-035 (rule 4: a successful simulated charge) |
| [ADR-014](ADR-014-logical-tenant-isolation.md) | Logical Tenant Isolation | Accepted (open naming item resolved) | ADR-020 (naming) |
| [ADR-015](ADR-015-identity-provider-aspnet-core-identity-and-openiddict.md) | Identity Provider: ASP.NET Core Identity with OpenIddict | Accepted (amended) | ADR-017, ADR-019 (R7 retirement period) |
| [ADR-016](ADR-016-browser-client-architecture-backend-for-frontend.md) | Browser Client Architecture: Backend-for-Frontend | Accepted | |
| [ADR-017](ADR-017-token-session-and-protocol-strategy.md) | Token, Session and Protocol Strategy | Accepted (amended) | ADR-019 (section 12 key rotation) |
| [ADR-018](ADR-018-account-security-tokens-and-security-email-delivery.md) | Account Security Tokens and Security Email Delivery | Accepted (section 4 amended) | ADR-042 (section 4: Identity's development mail sink is retired, Notification's sink replaces it; section 3 handover implemented) |
| [ADR-019](ADR-019-signing-and-encryption-key-rollover-and-retirement.md) | Signing and Encryption Key Rollover and Retirement | Accepted | |
| [ADR-020](ADR-020-tenant-merchant-naming-and-tenant-merchant-cardinality.md) | Tenant & Merchant Naming and Tenant-Merchant Cardinality | Accepted | |
| [ADR-021](ADR-021-merchant-invitations-and-membership-administration.md) | Merchant Invitations and Membership Administration | Accepted (amended) | ADR-022 (section 4 owner rule) |
| [ADR-022](ADR-022-self-service-tenant-onboarding.md) | Self-Service Tenant Onboarding | Accepted | |
| [ADR-023](ADR-023-integration-event-publishing-and-transactional-outbox-implementation.md) | Integration Event Publishing and the Transactional Outbox Implementation | Accepted (amended for Inventory, Order, Payment and Fulfillment; sections 7 and 8 applied) | ADR-028 (section 2 ordering for Inventory; the shared building block); ADR-033 (section 2 ordering for Order; the first consumer; the dead-letter reading); ADR-036 (section 2 ordering for Payment); ADR-039 (section 2 ordering for Fulfillment) |
| [ADR-024](ADR-024-catalog-service-design.md) | Catalog Service Design | Accepted | |
| [ADR-025](ADR-025-merchant-authorization-through-tenant-merchant-membership-verification.md) | Merchant Authorization through Tenant & Merchant Membership Verification | Accepted | |
| [ADR-026](ADR-026-inventory-service-design.md) | Inventory Service Design | Accepted | |
| [ADR-027](ADR-027-catalog-variant-verification-for-other-services.md) | Catalog Variant Verification for Other Services | Accepted | |
| [ADR-028](ADR-028-inventory-integration-events-and-shared-outbox-building-block.md) | Inventory Integration Events and the Shared Outbox Building Block | Accepted (section 4 amended) | ADR-033 (the block also holds the inbox consumer) |
| [ADR-029](ADR-029-cart-service-design.md) | Cart Service Design | Accepted (section 10 amended) | ADR-032 (internal checkout hand-off) |
| [ADR-030](ADR-030-cart-redis-cache-consistency.md) | Cart's Redis Cache and Its Consistency | Accepted | |
| [ADR-031](ADR-031-order-service-and-checkout-saga.md) | Order Service and the Checkout Saga | Accepted (sections 2, 6, 8 and 9 amended; section 10 resolved) | ADR-035 (payment, confirmation, cancellation during payment); ADR-038 (section 9: Order's first internal endpoint, the fulfillment snapshot); ADR-043 (section 9: Order's second internal endpoint, the notification context) |
| [ADR-032](ADR-032-cart-checkout-hand-off-to-order.md) | Cart Checkout Hand-off to Order | Accepted | |
| [ADR-033](ADR-033-order-integration-events-and-the-inbox-consumer.md) | Order Integration Events and the Inbox Consumer | Accepted (sections 1 and 4 amended) | ADR-036 (`OrderConfirmed`; several consumers per service) |
| [ADR-034](ADR-034-payment-service-design.md) | Payment Service Design | Accepted | |
| [ADR-035](ADR-035-checkout-payment-and-order-confirmation.md) | Checkout Payment and Order Confirmation | Accepted | |
| [ADR-036](ADR-036-payment-events-and-multiple-inbox-consumers.md) | Payment Events, OrderConfirmed, and Multiple Inbox Consumers per Service | Accepted | |
| [ADR-037](ADR-037-fulfillment-service-design.md) | Fulfillment Service Design | Accepted | |
| [ADR-038](ADR-038-order-fulfillment-snapshot-and-fulfillment-intake.md) | Order Fulfillment Snapshot and the Fulfillment Intake | Accepted | |
| [ADR-039](ADR-039-fulfillment-integration-events.md) | Fulfillment Integration Events and Its Consumer | Accepted | |
| [ADR-040](ADR-040-notification-service-design.md) | Notification Service Design | Accepted | |
| [ADR-041](ADR-041-email-provider-port-mailkit-smtp-adapter-and-development-sink.md) | Email Provider Port, the MailKit SMTP Adapter and the Development Sink | Accepted | |
| [ADR-042](ADR-042-security-email-intake-and-encrypted-transient-content.md) | Security-Email Intake and Encrypted Transient Content | Accepted | |
| [ADR-043](ADR-043-notification-recipient-resolution.md) | Notification Recipient Resolution | Accepted | |
| [ADR-044](ADR-044-notification-event-subscriptions.md) | Notification Event Subscriptions | Accepted | |

New ADRs use the next number and the same four sections: Context, Decision, Consequences and Alternatives considered.

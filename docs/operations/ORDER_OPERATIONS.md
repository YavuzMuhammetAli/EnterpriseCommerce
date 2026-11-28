# Order Operations

How to run, configure, observe and recover the Order service.

- **Decisions:** [ADR-031](../decisions/ADR-031-order-service-and-checkout-saga.md), [ADR-032](../decisions/ADR-032-cart-checkout-hand-off-to-order.md) and [ADR-033](../decisions/ADR-033-order-integration-events-and-the-inbox-consumer.md).
- **Contracts:** [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md) and [ORDER_EVENTS.md](../events/ORDER_EVENTS.md).

This document is completed in the closing milestone of Phase 7.

## 1. Local start

Completed at closure.

## 2. Configuration

Completed at closure.

## 3. Health

| Endpoint | Checks | Readiness |
|---|---|---|
| `/health`, `/health/live` | Nothing: the process answers | |
| `/health/ready` | SQL Server, and no pending migrations | yes |
| `/health/outbox` | The outbox relay (ADR-023 section 6) | never |
| `/health/consumer` | The `order.inventory-reservations` consumer | never |
| `/health/checkout` | The saga backlog: stuck sagas, and the oldest active saga | never |

## 4. Metrics and logs

Completed at closure.

## 5. Stuck sagas

Completed at closure.

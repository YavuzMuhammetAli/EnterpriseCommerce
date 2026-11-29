# Payment Operations

How to run, configure, monitor and recover the Payment service. Design: [ADR-034](../decisions/ADR-034-payment-service-design.md). Contract: [PAYMENT_API_CONTRACT.md](../api/PAYMENT_API_CONTRACT.md).

## 1. Local start

The commands and the required settings are completed with the service.

## 2. Configuration

The settings are completed with the service.

## 3. Health

| Endpoint | Meaning |
|---|---|
| `/health`, `/health/live` | The process is alive |
| `/health/ready` | The database is reachable and every migration is applied |
| `/health/outbox` | The event relay. It is never part of readiness. |
| `/health/consumer` | The `payment.orders` consumer. It is never part of readiness. |
| `/health/payments` | Payments needing intervention, stale reconciliation, the worker. It is never part of readiness. |

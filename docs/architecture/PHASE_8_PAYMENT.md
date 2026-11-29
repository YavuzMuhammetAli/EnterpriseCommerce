# Phase 8: Payment

- **Status:** in progress (authorized 2026-11-29). This document collects the design, the evidence, the measurements and the production gates as the slices land.
- **Decisions:** [ADR-034](../decisions/ADR-034-payment-service-design.md) (the Payment service), [ADR-035](../decisions/ADR-035-checkout-payment-and-order-confirmation.md) (checkout payment and confirmation), [ADR-036](../decisions/ADR-036-payment-events-and-multiple-inbox-consumers.md) (events and several inbox consumers per service).
- **Contracts:** [PAYMENT_API_CONTRACT.md](../api/PAYMENT_API_CONTRACT.md), [PAYMENT_EVENTS.md](../events/PAYMENT_EVENTS.md), and the Phase 8 additions to [ORDER_API_CONTRACT.md](../api/ORDER_API_CONTRACT.md) and [ORDER_EVENTS.md](../events/ORDER_EVENTS.md).
- **Operations:** [PAYMENT_OPERATIONS.md](../operations/PAYMENT_OPERATIONS.md).

## 1. Scope

Phase 8 adds the following:

- **The Payment service,** with a deterministic, durable simulated provider. It models a charge and a refund, by owner decision.
- **Order's payment request, commit and confirmation.**
- **Compensation of late successes** by refund.
- **Several inbox consumers per service** in the messaging building block.

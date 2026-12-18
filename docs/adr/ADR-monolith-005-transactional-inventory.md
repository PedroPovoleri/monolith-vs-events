# ADR-monolith-005: Transactional Inventory

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

The monolithic implementation must preserve the shared all-or-nothing reservation and no-overselling invariants under concurrent requests, while keeping the request path directly observable for comparison.

## Decision

- The monolith is one deployable application with a relational database as the authoritative store for sessions, ticket inventory, reservations, payment idempotency records, and reservation idempotency records.
- A reservation is one database transaction. It locks or conditionally updates the event session's inventory, verifies the full requested quantity, assigns distinct ticket numbers, and records the reservation and its idempotency result before commit. Insufficient inventory commits no partial reservation.
- Payment confirmation and ticket-state changes are committed in one transaction. Uniqueness constraints and state-transition checks prevent duplicate confirmation and prevent an expired reservation from being confirmed.
- Expiration is enforced in the transaction that processes a read or command when `expiresAt` has passed; a background worker may perform cleanup but is not the correctness mechanism.
- No message broker is placed in the monolith's reservation or payment critical path.

## Consequences

- The database transaction is the linearization point for a reservation or payment.
- Database locking/conditional writes and durable idempotency records are required for correctness; an in-memory check alone is insufficient.
- The implementation may use any relational database that provides the required transactional isolation and constraints; the shared API does not expose database details.

## Alternatives Considered

- **Reserve tickets with separate non-transactional reads and writes:** Rejected because concurrent requests could oversell or partially reserve an order.
- **Add a broker to the monolith's critical path:** Rejected because it would blur the architectural distinction being compared.

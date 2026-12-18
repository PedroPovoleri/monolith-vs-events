# ADR-event-006: Ordered Session Command Processing

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

The event-driven implementation must process reservations, payments, and expirations concurrently across sessions while preserving atomic inventory decisions within one event session. Its API must still satisfy the synchronous response contract in [ADR-shared-001](ADR-shared-001-synchronous-api-contract.md).

## Decision

- Reservation, payment, and expiration work is represented as durable commands and resulting domain events. The event stream for an event session (`eventId` plus `date`) is the authoritative ordering boundary.
- Commands for the same session are processed in order against committed session state. Different sessions may be processed concurrently.
- Every command carries its reservation or payment idempotency identity. Delivery may be at least once; handlers deduplicate identities and use event-stream revision/optimistic concurrency checks so retries cannot apply the same inventory transition twice.
- A successful command reply is correlated to its request identity and is sent only after the resulting event is durably committed.
- The HTTP adapter waits for that reply. If it reaches `API_COMMAND_TIMEOUT_MS`, it returns `504 COMMAND_OUTCOME_UNKNOWN`; it does not claim failure or cancel a command that may already be committed.
- Reservation and availability reads must reflect all events through the command revision whose success was returned. Implementations may read authoritative state directly or wait for a projection to reach that revision; stale projections must not be returned as current state.
- Expiration commands use the shared `expiresAt` boundary and are serialized with payment and reservation commands for their session.

## Consequences

- The broker/transport may redeliver commands; correctness comes from durable idempotency and revision checks, not an exactly-once delivery claim.
- Per-session ordering prevents two concurrent commands from allocating the same final ticket.
- The API adapter needs correlation, timeout, and retry handling, and reads need a consistency barrier.
- Broker, event-store, and projection technologies remain implementation choices and are not added to the public OpenAPI contract.

## Alternatives Considered

- **Process all sessions through one global queue:** Rejected because unrelated sessions would unnecessarily block each other.
- **Return immediately with `202 Accepted`:** Rejected because both implementations must use the shared synchronous contract.
- **Use an eventually consistent availability projection without a revision barrier:** Rejected because the suite must verify inventory immediately after a successful command.

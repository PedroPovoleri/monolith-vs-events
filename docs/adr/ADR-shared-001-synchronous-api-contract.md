# ADR-shared-001: Synchronous Reservation API Contract

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

The project compares monolithic and event-driven implementations using one external test suite. An asynchronous reservation endpoint (`202 Accepted` followed by polling) would favor the event-driven implementation's natural interaction model, while a synchronous endpoint may require it to wait for the reservation result. Different public contracts would make behavioral and latency comparisons less direct.

## Decision

Both implementations expose the same synchronous HTTP contract. `POST /reservations` returns `201 Created` with the reservation and assigned ticket numbers only after the requested inventory has been atomically reserved, or returns the defined error response. The event-driven implementation must wait for the command outcome before responding at this API boundary. `POST /reservations/{reservationId}/payments` similarly returns the final simulated payment outcome.

Reservation and availability reads use the same endpoints and response schemas in both implementations. Internal messaging, persistence, and processing strategies remain implementation-specific.

### HTTP Response Contract

- `POST /reservations` returns `201` with the `Reservation` body after atomic reservation. An identical retry with the same `Idempotency-Key` replays the original status and body. Invalid input returns `400`, an unknown event session returns `404`, and insufficient inventory or reuse of the key with a different payload returns `409` with an `Error` body.
- `POST /reservations/{reservationId}/payments` returns `200` with the confirmed `Reservation` body on success. A simulated failure returns `402` with an `Error` body and leaves the reservation `reserved`. An identical retry with the same `paymentRequestId` and input replays the original status and body. Invalid input returns `400`, an unknown reservation returns `404`, and an expired reservation, a different payment request for an already confirmed reservation, or reuse of a payment request ID with different input returns `409` with an `Error` body.
- A synchronous command that does not return an outcome within the shared response timeout returns `504` with an `Error` body. The outcome may still be committed; clients must retry with the same idempotency identity and identical input. See [ADR-shared-002](ADR-shared-002-command-timeout-and-idempotent-retry.md).
- `GET /reservations/{reservationId}` and the session availability endpoint return `200` with their respective resource bodies, `400` for invalid input, and `404` when the requested resource does not exist.

The normative schemas and error reason values are defined in `shared-spec/openapi.yaml`.

## Consequences

- The external test suite can run unchanged against both implementations and assert the same state transitions.
- The event-driven API adapter must correlate the command with its outcome and handle timeouts without returning a success-shaped response when the outcome is unknown.
- Request latency includes the time required to obtain the committed outcome; this is part of the measured API behavior, not hidden by returning `202`.
- The implementations may differ internally, but must preserve the same idempotency, atomicity, and error semantics.

## Alternatives Considered

- **Use `202 Accepted` and polling for both implementations:** Rejected for this comparison because it changes the client workflow and adds polling behavior and timing to the shared contract.
- **Use different contracts for each implementation:** Rejected because it prevents a single external suite from comparing equivalent behavior.

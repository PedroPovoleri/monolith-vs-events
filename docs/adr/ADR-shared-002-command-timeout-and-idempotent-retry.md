# ADR-shared-002: Command Timeout and Idempotent Retry

- **Status:** Accepted
- **Date:** 2026-12-18

## Context

The shared API is synchronous even when a command is processed asynchronously inside an implementation. Network or processing delays can prevent a response from arriving before the caller's deadline, even when the command has already been accepted or committed. Retrying such a request must not reserve or sell tickets twice.

## Decision

- Reservation creation requires `Idempotency-Key`. The identity is scoped to reservation creation and bound to the complete request body.
- Payment requires `paymentRequestId`, scoped to its reservation and bound to the request body and simulation parameters (`latencyMs` and `simulateFailure`).
- Repeating an identical request with the same identity replays its original HTTP status and body. Reusing an identity with different input returns `409 IDEMPOTENCY_KEY_REUSED`.
- Idempotency records are durable and retained with their reservation/payment records. A retry in progress joins or observes the original operation; it must not start a second inventory or payment effect.
- Both implementations use `API_COMMAND_TIMEOUT_MS`, default `5000` milliseconds and minimum `1`. Invalid configuration prevents startup. If a reservation or payment command has no result before this deadline, return `504` with `reason: COMMAND_OUTCOME_UNKNOWN`. The command may continue and commit after the response.
- A client recovering from `504` retries the same operation with the same identity and identical input. It must not infer that the command failed from the timeout.

## Consequences

- The timeout and idempotency behavior is observable and identical across implementations.
- The monolith must not cancel an already accepted command merely because its HTTP waiter timed out.
- The event-driven adapter must correlate replies to durable command identities and suppress duplicate effects.
- `shared-spec/openapi.yaml` defines `504` and the `COMMAND_OUTCOME_UNKNOWN` error reason. `shared-spec/scenarios.md` tests a delayed payment and safe retry.

## Alternatives Considered

- **Return `202 Accepted` for commands that outlive the request:** Rejected to preserve the synchronous contract defined in [ADR-shared-001](ADR-shared-001-synchronous-api-contract.md).
- **Treat timeout as command failure:** Rejected because the command may already have committed, which could lead clients to create duplicate reservations or payments.
